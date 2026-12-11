using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WireFox.Services
{
    /// <summary>
    /// Ephemeral Windows Filtering Platform (WFP) Kill Switch.
    /// Opens a dynamic WFP engine session (FWPM_SESSION_FLAG_DYNAMIC) so the Windows kernel
    /// automatically vaporizes every filter the instant WireFox exits, crashes, or reboots,
    /// guaranteeing zero persistent lockups across reboots.
    /// </summary>
    public sealed class WfpKillSwitchService : IDisposable
    {
        private static readonly Lazy<WfpKillSwitchService> _instance = new(() => new WfpKillSwitchService());
        public static WfpKillSwitchService Instance => _instance.Value;

        private readonly object _lock = new();
        private IntPtr _engineHandle = IntPtr.Zero;
        private bool _isEngaged;

        public bool IsEngaged
        {
            get { lock (_lock) { return _isEngaged; } }
        }

        public event Action<bool>? KillSwitchStateChanged;

        // Dedicated WireFox WFP Sublayer GUID
        internal static readonly Guid WireFoxSubLayerKey = new("8E2C4D71-6B4A-4C92-9F31-5D1A2B7E4F01");

        // Well-known Windows Filtering Platform Layer GUIDs (fwpmu.h)
        internal static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V4 = new("C38D57D1-05A7-4C33-904F-7FBCEEE60E82");
        internal static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V6 = new("4A72393B-319F-44BC-84C3-BA54DCB3B6B4");

        // Well-known WFP Condition Field GUIDs
        internal static readonly Guid FWPM_CONDITION_IP_REMOTE_ADDRESS = new("B235AE9A-1D64-49B8-A44C-5FF3D9095045");
        internal static readonly Guid FWPM_CONDITION_IP_REMOTE_PORT = new("C35A604D-D22B-4E1A-91B4-68F674EE674B");
        internal static readonly Guid FWPM_CONDITION_IP_PROTOCOL = new("3971EF2B-623E-4F9A-8CB1-6E79B806B9A7");
        internal static readonly Guid FWPM_CONDITION_IP_LOCAL_INTERFACE = new("4CD62A49-59C3-4969-B7F3-BDA5D32890A4");
        internal static readonly Guid FWPM_CONDITION_FLAGS = new("632CE23B-5167-435C-86D7-E903684AA80C");

        private const uint RPC_C_AUTHN_DEFAULT = 0xFFFFFFFF;
        private const uint FWPM_SESSION_FLAG_DYNAMIC = 0x00000001;
        private const uint FWP_E_ALREADY_EXISTS = 0x80320009;
        private const uint FWP_E_SUBLAYER_NOT_FOUND = 0x80320007;
        private const uint FWP_E_IN_USE = 0x8032001D;

        private const uint FWP_ACTION_BLOCK = 0x00001001;
        private const uint FWP_ACTION_PERMIT = 0x00001002;

        private const uint FWP_CONDITION_FLAG_IS_LOOPBACK = 0x00000001;

        internal const uint FWP_DATA_UINT8 = 1;
        internal const uint FWP_DATA_UINT16 = 2;
        internal const uint FWP_DATA_UINT32 = 3;
        internal const uint FWP_DATA_UINT64 = 4;
        internal const uint FWP_DATA_V4_ADDR_MASK = 0x100; // FWP_SINGLE_DATA_TYPE_MAX (0xFF) + 1
        internal const uint FWP_DATA_V6_ADDR_MASK = 0x101; // FWP_V4_ADDR_MASK + 1

        internal const uint FWP_MATCH_EQUAL = 0;
        internal const uint FWP_MATCH_FLAGS_ALL_SET = 7;

        internal const byte IPPROTO_ICMP = 1;
        internal const byte IPPROTO_TCP = 6;
        internal const byte IPPROTO_UDP = 17;
        internal const byte IPPROTO_ICMPV6 = 58;

        // Filter weights inside WireFox sublayer (higher wins)
        internal const byte WEIGHT_BLOCK_ALL = 1;
        internal const byte WEIGHT_PERMIT_CARVEOUT = 10;

        #region Win32 WFP Structs (x64 verified)

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_DISPLAY_DATA0
        {
            public IntPtr name;
            public IntPtr description;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWP_BYTE_BLOB
        {
            public uint size;
            public IntPtr data;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_SESSION0
        {
            public Guid sessionKey;
            public FWPM_DISPLAY_DATA0 displayData;
            public uint flags;
            public uint txnWaitTimeoutInMSec;
            public uint processId;
            public IntPtr sid;
            public IntPtr username;
            [MarshalAs(UnmanagedType.U1)]
            public bool kernelMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_SUBLAYER0
        {
            public Guid subLayerKey;
            public FWPM_DISPLAY_DATA0 displayData;
            public ushort flags;
            public IntPtr providerKey;
            public FWP_BYTE_BLOB providerData;
            public ushort weight;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct FWP_VALUE0
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public byte uint8;
            [FieldOffset(8)] public ushort uint16;
            [FieldOffset(8)] public uint uint32;
            [FieldOffset(8)] public IntPtr ptrValue; // UINT64*, FWP_V4_ADDR_AND_MASK*, FWP_V6_ADDR_AND_MASK*
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_FILTER_CONDITION0
        {
            public Guid fieldKey;
            public uint matchType;
            public FWP_VALUE0 conditionValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_ACTION0
        {
            public uint type;
            public Guid filterType;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWPM_FILTER0
        {
            public Guid filterKey;
            public FWPM_DISPLAY_DATA0 displayData;
            public uint flags;
            public IntPtr providerKey;
            public FWP_BYTE_BLOB providerData;
            public Guid layerKey;
            public Guid subLayerKey;
            public FWP_VALUE0 weight;
            public uint numFilterConditions;
            public IntPtr filterCondition;
            public FWPM_ACTION0 action;
            public ulong rawContext;
            public IntPtr reserved;
            public ulong filterId;
            public FWP_VALUE0 effectiveWeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct FWP_V4_ADDR_AND_MASK
        {
            public uint addr;
            public uint mask;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct FWP_V6_ADDR_AND_MASK
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] addr;
            public byte prefixLength;
        }

        #endregion

        #region Win32 P/Invoke (fwpuclnt.dll)

        [DllImport("iphlpapi.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmEngineOpen0(
            [MarshalAs(UnmanagedType.LPWStr)] string? serverName,
            uint authnService,
            IntPtr authIdentity,
            ref FWPM_SESSION0 session,
            out IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmEngineClose0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmSubLayerAdd0(
            IntPtr engineHandle,
            ref FWPM_SUBLAYER0 subLayer,
            IntPtr sd);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmSubLayerDeleteByKey0(
            IntPtr engineHandle,
            ref Guid key);

        [DllImport("fwpuclnt.dll", CallingConvention = CallingConvention.Winapi)]
        private static extern uint FwpmFilterAdd0(
            IntPtr engineHandle,
            ref FWPM_FILTER0 filter,
            IntPtr sd,
            out ulong id);

        #endregion

        /// <summary>
        /// Belt-and-suspenders startup sweeper: removes any stale non-dynamic WireFox sublayer
        /// if one somehow existed, guaranteeing clean connectivity on boot.
        /// </summary>
        public void RunStartupSanitySweep()
        {
            try
            {
                var session = new FWPM_SESSION0
                {
                    flags = FWPM_SESSION_FLAG_DYNAMIC
                };
                uint openRes = FwpmEngineOpen0(null, RPC_C_AUTHN_DEFAULT, IntPtr.Zero, ref session, out IntPtr handle);
                if (openRes != 0 || handle == IntPtr.Zero)
                {
                    LoggingService.Instance.Debug("WfpKillSwitch", $"Startup sanity sweep skipped (FwpmEngineOpen0 returned 0x{openRes:X8}).");
                    return;
                }

                try
                {
                    Guid subKey = WireFoxSubLayerKey;
                    uint delRes = FwpmSubLayerDeleteByKey0(handle, ref subKey);
                    if (delRes == 0)
                    {
                        LoggingService.Instance.Warning("WfpKillSwitch", "Startup sanity sweep removed a stale WireFox WFP sublayer.");
                    }
                    else if (delRes != FWP_E_SUBLAYER_NOT_FOUND && delRes != FWP_E_IN_USE)
                    {
                        LoggingService.Instance.Debug("WfpKillSwitch", $"Startup sanity sweep result: 0x{delRes:X8}");
                    }
                }
                finally
                {
                    FwpmEngineClose0(handle);
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Debug("WfpKillSwitch", $"Startup sanity sweep exception: {ex.Message}");
            }
        }

        /// <summary>
        /// Engages the ephemeral WFP Kill Switch (blocks all outbound IPv4/IPv6 traffic except
        /// loopback, DHCP, optional local gateway, optional WireGuard endpoint IP/port, and
        /// traffic routed inside the active VPN tunnel interface LUID).
        /// Closing the handle or terminating WireFox immediately vaporizes all rules in kernel.
        /// </summary>
        public bool Engage(string? gatewayIp = null, string? vpnEndpoint = null, string? tunnelInterfaceName = null)
        {
            bool newlyEngaged = false;
            lock (_lock)
            {
                if (_isEngaged && _engineHandle != IntPtr.Zero)
                {
                    return true;
                }

                var allocs = new List<IntPtr>();
                IntPtr handle = IntPtr.Zero;

                try
                {
                    var session = new FWPM_SESSION0
                    {
                        flags = FWPM_SESSION_FLAG_DYNAMIC,
                        displayData = MakeDisplayData("WireFox Ephemeral Kill Switch", "Dynamic anti-leak session; auto-removed on process exit.", allocs)
                    };

                    uint res = FwpmEngineOpen0(null, RPC_C_AUTHN_DEFAULT, IntPtr.Zero, ref session, out handle);
                    if (res != 0 || handle == IntPtr.Zero)
                    {
                        LoggingService.Instance.Error("WfpKillSwitch", $"Failed to open dynamic WFP session (0x{res:X8}).");
                        return false;
                    }

                    res = FwpmTransactionBegin0(handle, 0);
                    if (res != 0)
                    {
                        LoggingService.Instance.Error("WfpKillSwitch", $"FwpmTransactionBegin0 failed (0x{res:X8}).");
                        FwpmEngineClose0(handle);
                        return false;
                    }

                    var subLayer = new FWPM_SUBLAYER0
                    {
                        subLayerKey = WireFoxSubLayerKey,
                        displayData = MakeDisplayData("WireFox Kill Switch Sublayer", "Ephemeral outbound anti-leak filters.", allocs),
                        weight = 0x7FFF
                    };

                    res = FwpmSubLayerAdd0(handle, ref subLayer, IntPtr.Zero);
                    if (res != 0 && res != FWP_E_ALREADY_EXISTS)
                    {
                        LoggingService.Instance.Error("WfpKillSwitch", $"FwpmSubLayerAdd0 failed (0x{res:X8}).");
                        FwpmTransactionAbort0(handle);
                        FwpmEngineClose0(handle);
                        return false;
                    }

                    // 1. Blanket BLOCK all outbound IPv4 & IPv6 (low weight)
                    AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, WireFoxSubLayerKey, FWP_ACTION_BLOCK, WEIGHT_BLOCK_ALL,
                        "WireFox KillSwitch Block All IPv4", Array.Empty<FWPM_FILTER_CONDITION0>(), allocs);
                    AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V6, WireFoxSubLayerKey, FWP_ACTION_BLOCK, WEIGHT_BLOCK_ALL,
                        "WireFox KillSwitch Block All IPv6", Array.Empty<FWPM_FILTER_CONDITION0>(), allocs);

                    // 2. PERMIT Loopback (IPv4 + IPv6)
                    var loopbackCond = new[]
                    {
                        new FWPM_FILTER_CONDITION0
                        {
                            fieldKey = FWPM_CONDITION_FLAGS,
                            matchType = FWP_MATCH_FLAGS_ALL_SET,
                            conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT32, uint32 = FWP_CONDITION_FLAG_IS_LOOPBACK }
                        }
                    };
                    AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT,
                        "WireFox KillSwitch Permit Loopback V4", loopbackCond, allocs);
                    AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V6, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT,
                        "WireFox KillSwitch Permit Loopback V6", loopbackCond, allocs);

                    // 3. PERMIT DHCP (UDP 67/68 IPv4, UDP 547 IPv6)
                    AddUdpPortPermit(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, 67, "WireFox KillSwitch Permit DHCPv4 Server", allocs);
                    AddUdpPortPermit(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, 68, "WireFox KillSwitch Permit DHCPv4 Client", allocs);
                    AddUdpPortPermit(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V6, 547, "WireFox KillSwitch Permit DHCPv6 Server", allocs);

                    // 4. PERMIT Local Gateway ICMP only (for WireFox reachability probes; blocks router DNS leaks on UDP/TCP 53)
                    if (TryParseIpAddress(gatewayIp, out var gwIp) && gwIp != null)
                    {
                        AddRemoteIpPermit(handle, gwIp, null, "WireFox KillSwitch Permit Gateway ICMP", allocs,
                            GetGatewayPermitProtocol(gwIp.AddressFamily));
                    }

                    // 5. PERMIT VPN Endpoint IP + UDP Port (so WireGuard/AmneziaWG can still re-handshake)
                    if (TryParseEndpoint(vpnEndpoint, out var epIp, out ushort epPort) && epIp != null)
                    {
                        AddRemoteIpPermit(handle, epIp, epPort > 0 ? epPort : null, "WireFox KillSwitch Permit VPN Endpoint", allocs);
                    }

                    // 6. PERMIT traffic inside the VPN tunnel interface LUID so health probes succeed upon recovery
                    if (TryGetInterfaceLuid(tunnelInterfaceName, out ulong tunnelLuid))
                    {
                        IntPtr luidPtr = Marshal.AllocHGlobal(sizeof(ulong));
                        allocs.Add(luidPtr);
                        Marshal.WriteInt64(luidPtr, unchecked((long)tunnelLuid));

                        var ifaceCond = new[]
                        {
                            new FWPM_FILTER_CONDITION0
                            {
                                fieldKey = FWPM_CONDITION_IP_LOCAL_INTERFACE,
                                matchType = FWP_MATCH_EQUAL,
                                conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT64, ptrValue = luidPtr }
                            }
                        };
                        AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT,
                            "WireFox KillSwitch Permit Tunnel Interface V4", ifaceCond, allocs);
                        AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V6, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT,
                            "WireFox KillSwitch Permit Tunnel Interface V6", ifaceCond, allocs);
                    }

                    res = FwpmTransactionCommit0(handle);
                    if (res != 0)
                    {
                        LoggingService.Instance.Error("WfpKillSwitch", $"FwpmTransactionCommit0 failed (0x{res:X8}).");
                        FwpmTransactionAbort0(handle);
                        FwpmEngineClose0(handle);
                        return false;
                    }

                    _engineHandle = handle;
                    _isEngaged = true;
                    newlyEngaged = true;
                    LoggingService.Instance.Warning("WfpKillSwitch",
                        $"Ephemeral WFP Kill Switch ENGAGED (Tunnel={tunnelInterfaceName ?? "none"}, Gateway={gatewayIp ?? "none"}, Endpoint={vpnEndpoint ?? "none"}).");
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WfpKillSwitch", "Engage failed", ex);
                    if (handle != IntPtr.Zero)
                    {
                        try { FwpmTransactionAbort0(handle); } catch { }
                        try { FwpmEngineClose0(handle); } catch { }
                    }
                    return false;
                }
                finally
                {
                    FreeAll(allocs);
                }
            }

            if (newlyEngaged)
            {
                KillSwitchStateChanged?.Invoke(true);
            }
            return true;
        }

        /// <summary>
        /// Disengages the kill switch by closing the dynamic WFP session handle,
        /// immediately vaporizing all dynamic filters in the Windows kernel.
        /// </summary>
        public void Disengage()
        {
            bool wasEngaged = false;
            lock (_lock)
            {
                if (_engineHandle != IntPtr.Zero)
                {
                    try
                    {
                        FwpmEngineClose0(_engineHandle);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.Instance.Debug("WfpKillSwitch", $"FwpmEngineClose0 exception: {ex.Message}");
                    }
                    _engineHandle = IntPtr.Zero;
                }

                if (_isEngaged)
                {
                    _isEngaged = false;
                    wasEngaged = true;
                    LoggingService.Instance.Info("WfpKillSwitch", "Ephemeral WFP Kill Switch DISENGAGED (normal traffic restored).");
                }
            }

            if (wasEngaged)
            {
                KillSwitchStateChanged?.Invoke(false);
            }
        }

        internal static bool TryGetInterfaceLuid(string? interfaceName, out ulong luid)
        {
            luid = 0;
            if (string.IsNullOrWhiteSpace(interfaceName)) return false;

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (string.Equals(ni.Name, interfaceName, StringComparison.OrdinalIgnoreCase))
                    {
                        var ipProps = ni.GetIPProperties();
                        uint ifIndex = 0;
                        try
                        {
                            var v4 = ipProps.GetIPv4Properties();
                            if (v4 != null && v4.Index > 0) ifIndex = (uint)v4.Index;
                        }
                        catch { }

                        if (ifIndex == 0)
                        {
                            try
                            {
                                var v6 = ipProps.GetIPv6Properties();
                                if (v6 != null && v6.Index > 0) ifIndex = (uint)v6.Index;
                            }
                            catch { }
                        }

                        if (ifIndex > 0 && ConvertInterfaceIndexToLuid(ifIndex, out ulong resolved) == 0 && resolved != 0)
                        {
                            luid = resolved;
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Test-only helper: opens a dynamic WFP session scoped strictly to a single loopback
        /// TCP port (127.0.0.1:port) so live kernel WFP filtering and auto-cleanup on handle close
        /// can be verified without touching real internet traffic.
        /// </summary>
        internal static IntPtr OpenScopedLoopbackTestSession(ushort tcpPort, bool includeHigherWeightPermit, Guid subLayerKey)
        {
            var allocs = new List<IntPtr>();
            IntPtr handle = IntPtr.Zero;
            try
            {
                var session = new FWPM_SESSION0
                {
                    flags = FWPM_SESSION_FLAG_DYNAMIC,
                    displayData = MakeDisplayData("WireFox WFP Test Session", "Scoped loopback test.", allocs)
                };

                uint res = FwpmEngineOpen0(null, RPC_C_AUTHN_DEFAULT, IntPtr.Zero, ref session, out handle);
                if (res != 0 || handle == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"FwpmEngineOpen0 failed with 0x{res:X8}");
                }

                res = FwpmTransactionBegin0(handle, 0);
                if (res != 0) throw new InvalidOperationException($"FwpmTransactionBegin0 failed with 0x{res:X8}");

                var subLayer = new FWPM_SUBLAYER0
                {
                    subLayerKey = subLayerKey,
                    displayData = MakeDisplayData("WireFox WFP Test Sublayer", "Scoped loopback test.", allocs),
                    weight = 0x7FFE
                };
                res = FwpmSubLayerAdd0(handle, ref subLayer, IntPtr.Zero);
                if (res != 0 && res != FWP_E_ALREADY_EXISTS)
                {
                    throw new InvalidOperationException($"FwpmSubLayerAdd0 failed with 0x{res:X8}");
                }

                var addrMaskPtr = AllocV4AddrMask(IPAddress.Loopback, 0xFFFFFFFF, allocs);
                var conds = new[]
                {
                    new FWPM_FILTER_CONDITION0
                    {
                        fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                        matchType = FWP_MATCH_EQUAL,
                        conditionValue = new FWP_VALUE0 { type = FWP_DATA_V4_ADDR_MASK, ptrValue = addrMaskPtr }
                    },
                    new FWPM_FILTER_CONDITION0
                    {
                        fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                        matchType = FWP_MATCH_EQUAL,
                        conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT8, uint8 = IPPROTO_TCP }
                    },
                    new FWPM_FILTER_CONDITION0
                    {
                        fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                        matchType = FWP_MATCH_EQUAL,
                        conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT16, uint16 = tcpPort }
                    }
                };

                AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, subLayerKey, FWP_ACTION_BLOCK, WEIGHT_BLOCK_ALL,
                    "WireFox Test Block Loopback Port", conds, allocs);

                if (includeHigherWeightPermit)
                {
                    AddFilterChecked(handle, FWPM_LAYER_ALE_AUTH_CONNECT_V4, subLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT,
                        "WireFox Test Permit Loopback Port", conds, allocs);
                }

                res = FwpmTransactionCommit0(handle);
                if (res != 0) throw new InvalidOperationException($"FwpmTransactionCommit0 failed with 0x{res:X8}");

                return handle;
            }
            catch
            {
                if (handle != IntPtr.Zero)
                {
                    try { FwpmTransactionAbort0(handle); } catch { }
                    try { FwpmEngineClose0(handle); } catch { }
                }
                throw;
            }
            finally
            {
                FreeAll(allocs);
            }
        }

        internal static void CloseRawHandle(IntPtr handle)
        {
            if (handle != IntPtr.Zero)
            {
                FwpmEngineClose0(handle);
            }
        }

        internal static bool TryParseIpAddress(string? ipStr, out IPAddress? ip)
        {
            ip = null;
            if (string.IsNullOrWhiteSpace(ipStr)) return false;
            return IPAddress.TryParse(ipStr.Trim(), out ip);
        }

        internal static bool TryParseEndpoint(string? endpoint, out IPAddress? ip, out ushort port)
        {
            ip = null;
            port = 0;
            if (string.IsNullOrWhiteSpace(endpoint)) return false;

            string trimmed = endpoint.Trim();
            if (IPEndPoint.TryParse(trimmed, out var parsed))
            {
                ip = parsed.Address;
                port = (ushort)parsed.Port;
                return true;
            }

            // Hostname:Port fallback, attempt quick local resolution if needed
            int lastColon = trimmed.LastIndexOf(':');
            if (lastColon > 0 && ushort.TryParse(trimmed.Substring(lastColon + 1), out ushort parsedPort))
            {
                string host = trimmed.Substring(0, lastColon).Trim('[', ']');
                if (IPAddress.TryParse(host, out var directIp))
                {
                    ip = directIp;
                    port = parsedPort;
                    return true;
                }
            }

            return false;
        }

        internal static uint ToHostOrderUInt32(IPAddress ipv4)
        {
            byte[] bytes = ipv4.GetAddressBytes();
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }

        private static void AddUdpPortPermit(IntPtr handle, Guid layer, ushort remotePort, string name, List<IntPtr> allocs)
        {
            var conds = new[]
            {
                new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT8, uint8 = IPPROTO_UDP }
                },
                new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT16, uint16 = remotePort }
                }
            };
            AddFilterChecked(handle, layer, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT, name, conds, allocs);
        }

        internal static byte GetGatewayPermitProtocol(AddressFamily family)
        {
            return family == AddressFamily.InterNetworkV6 ? IPPROTO_ICMPV6 : IPPROTO_ICMP;
        }

        private static void AddRemoteIpPermit(IntPtr handle, IPAddress ip, ushort? udpPort, string name, List<IntPtr> allocs, byte? ipProtocol = null)
        {
            var condList = new List<FWPM_FILTER_CONDITION0>();
            Guid layer;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                layer = FWPM_LAYER_ALE_AUTH_CONNECT_V4;
                IntPtr maskPtr = AllocV4AddrMask(ip, 0xFFFFFFFF, allocs);
                condList.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_V4_ADDR_MASK, ptrValue = maskPtr }
                });
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                layer = FWPM_LAYER_ALE_AUTH_CONNECT_V6;
                IntPtr maskPtr = AllocV6AddrMask(ip, 128, allocs);
                condList.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_V6_ADDR_MASK, ptrValue = maskPtr }
                });
            }
            else
            {
                return;
            }

            if (udpPort.HasValue)
            {
                condList.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT8, uint8 = IPPROTO_UDP }
                });
                condList.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT16, uint16 = udpPort.Value }
                });
            }
            else if (ipProtocol.HasValue)
            {
                condList.Add(new FWPM_FILTER_CONDITION0
                {
                    fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                    matchType = FWP_MATCH_EQUAL,
                    conditionValue = new FWP_VALUE0 { type = FWP_DATA_UINT8, uint8 = ipProtocol.Value }
                });
            }

            AddFilterChecked(handle, layer, WireFoxSubLayerKey, FWP_ACTION_PERMIT, WEIGHT_PERMIT_CARVEOUT, name, condList.ToArray(), allocs);
        }

        private static void AddFilterChecked(
            IntPtr handle,
            Guid layerKey,
            Guid subLayerKey,
            uint actionType,
            byte weight,
            string name,
            FWPM_FILTER_CONDITION0[] conditions,
            List<IntPtr> allocs)
        {
            IntPtr condsPtr = IntPtr.Zero;
            if (conditions.Length > 0)
            {
                int condSize = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                condsPtr = Marshal.AllocHGlobal(condSize * conditions.Length);
                allocs.Add(condsPtr);
                for (int i = 0; i < conditions.Length; i++)
                {
                    Marshal.StructureToPtr(conditions[i], IntPtr.Add(condsPtr, i * condSize), false);
                }
            }

            var filter = new FWPM_FILTER0
            {
                displayData = MakeDisplayData(name, "WireFox dynamic filter.", allocs),
                layerKey = layerKey,
                subLayerKey = subLayerKey,
                weight = new FWP_VALUE0 { type = FWP_DATA_UINT8, uint8 = weight },
                numFilterConditions = (uint)conditions.Length,
                filterCondition = condsPtr,
                action = new FWPM_ACTION0 { type = actionType }
            };

            uint res = FwpmFilterAdd0(handle, ref filter, IntPtr.Zero, out _);
            if (res != 0)
            {
                throw new InvalidOperationException($"FwpmFilterAdd0 ('{name}') failed with 0x{res:X8}");
            }
        }

        private static IntPtr AllocV4AddrMask(IPAddress ipv4, uint mask, List<IntPtr> allocs)
        {
            var val = new FWP_V4_ADDR_AND_MASK
            {
                addr = ToHostOrderUInt32(ipv4),
                mask = mask
            };
            IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V4_ADDR_AND_MASK>());
            allocs.Add(ptr);
            Marshal.StructureToPtr(val, ptr, false);
            return ptr;
        }

        private static IntPtr AllocV6AddrMask(IPAddress ipv6, byte prefixLen, List<IntPtr> allocs)
        {
            var val = new FWP_V6_ADDR_AND_MASK
            {
                addr = ipv6.GetAddressBytes(),
                prefixLength = prefixLen
            };
            IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_V6_ADDR_AND_MASK>());
            allocs.Add(ptr);
            Marshal.StructureToPtr(val, ptr, false);
            return ptr;
        }

        private static FWPM_DISPLAY_DATA0 MakeDisplayData(string name, string description, List<IntPtr> allocs)
        {
            IntPtr namePtr = Marshal.StringToHGlobalUni(name);
            IntPtr descPtr = Marshal.StringToHGlobalUni(description);
            allocs.Add(namePtr);
            allocs.Add(descPtr);
            return new FWPM_DISPLAY_DATA0 { name = namePtr, description = descPtr };
        }

        private static void FreeAll(List<IntPtr> allocs)
        {
            foreach (var ptr in allocs)
            {
                if (ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            allocs.Clear();
        }

        public void Dispose()
        {
            Disengage();
        }
    }
}
