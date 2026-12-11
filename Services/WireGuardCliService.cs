using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace WireFox.Services
{
    public enum TunnelBackend
    {
        WireGuard,
        AmneziaWG
    }

    public class WireGuardTunnelInfo
    {
        public string InterfaceName { get; set; } = string.Empty;
        public TunnelBackend Backend { get; set; } = TunnelBackend.WireGuard;
        public bool IsActive { get; set; }
        public bool IsServiceInstalled { get; set; }
        public bool IsServiceRunning { get; set; }
        public string? ConfigPath { get; set; }
        public DateTime? LatestHandshakeUtc { get; set; }
        public string? Endpoint { get; set; }
        public string? AllowedIps { get; set; }
        public long TransferRxBytes { get; set; }
        public long TransferTxBytes { get; set; }

        public string FormattedTransfer
        {
            get
            {
                if (TransferRxBytes == 0 && TransferTxBytes == 0) return "0 B sent, 0 B received";
                return $"{FormatBytes(TransferTxBytes)} sent, {FormatBytes(TransferRxBytes)} received";
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }
    }

    public class WireGuardCliService
    {
        private static readonly Lazy<WireGuardCliService> _instance = new(() => new WireGuardCliService());
        public static WireGuardCliService Instance => _instance.Value;

        private static readonly Regex InterfaceNameRegex = new(@"^[a-zA-Z0-9_=+.-]{1,32}$", RegexOptions.Compiled);
        private static readonly Regex AllowedIpsRegex = new(@"^[0-9a-fA-F:.,/ ]+$", RegexOptions.Compiled);

        public static bool IsValidInterfaceName(string? name) => !string.IsNullOrWhiteSpace(name) && InterfaceNameRegex.IsMatch(name);

        private static readonly HashSet<string> AmneziaWgConfigKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "Jc", "Jmin", "Jmax",
            "S1", "S2", "S3", "S4",
            "H1", "H2", "H3", "H4",
            "I1", "I2", "I3", "I4", "I5"
        };

        private const string WireGuardServicePrefix = "WireGuardTunnel$";
        private const string AmneziaWgServicePrefix = "AmneziaWGTunnel$";
        private const string WireGuardDpapiDir = @"C:\Program Files\WireGuard\Data\Configurations";
        private const string AmneziaWgDpapiDir = @"C:\Program Files\AmneziaWG\Data\Configurations";

        private string? _wireguardExePath;
        private string? _wgExePath;
        private string? _amneziaWgExePath;
        private string? _awgExePath;
        private readonly System.Threading.SemaphoreSlim _tunnelOperationLock = new(1, 1);

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        private static extern int DnsFlushResolverCache();

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(
            IntPtr hService,
            int infoLevel,
            IntPtr lpBuffer,
            uint cbBufSize,
            out uint pcbBytesNeeded);

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public int dwServiceType;
            public int dwCurrentState;
            public int dwControlsAccepted;
            public int dwWin32ExitCode;
            public int dwServiceSpecificExitCode;
            public int dwCheckPoint;
            public int dwWaitHint;
            public int dwProcessId;
            public int dwServiceFlags;
        }

        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const int SC_STATUS_PROCESS_INFO = 0;

        public static int GetServiceProcessId(string serviceName)
        {
            IntPtr hSCM = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (hSCM == IntPtr.Zero) return 0;

            try
            {
                IntPtr hService = OpenService(hSCM, serviceName, SERVICE_QUERY_STATUS);
                if (hService == IntPtr.Zero) return 0;

                try
                {
                    int size = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                    IntPtr buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (QueryServiceStatusEx(hService, SC_STATUS_PROCESS_INFO, buffer, (uint)size, out _))
                        {
                            var status = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buffer);
                            return status.dwProcessId;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
                finally
                {
                    CloseServiceHandle(hService);
                }
            }
            catch { }
            finally
            {
                CloseServiceHandle(hSCM);
            }
            return 0;
        }

        public bool ForceKillServiceProcess(string serviceName)
        {
            try
            {
                int pid = GetServiceProcessId(serviceName);
                if (pid > 0)
                {
                    try
                    {
                        var proc = Process.GetProcessById(pid);
                        bool isExpectedProcess = serviceName.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase)
                            ? proc.ProcessName.Contains("amneziawg", StringComparison.OrdinalIgnoreCase)
                            : proc.ProcessName.Contains("wireguard", StringComparison.OrdinalIgnoreCase);

                        if (isExpectedProcess)
                        {
                            LoggingService.Instance.Warning("WireGuardCli", 
                                $"Forcefully terminating hung service process '{proc.ProcessName}' (PID: {pid})...");
                            proc.Kill(true);
                            proc.WaitForExit(3000);
                            return true;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // Process already exited
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Debug("WireGuardCli", $"ForceKillServiceProcess query exception for '{serviceName}': {ex.Message}");
            }

            // Fallback: taskkill by service filter
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/F /FI \"SERVICES eq {serviceName}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var tk = Process.Start(psi);
                tk?.WaitForExit(3000);
                return tk?.ExitCode == 0;
            }
            catch { }

            return false;
        }

        public void FlushDnsCache()
        {
            try
            {
                DnsFlushResolverCache();
                LoggingService.Instance.Debug("WireGuardCli", "DNS resolver cache flushed via dnsapi.dll");
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Debug("WireGuardCli", $"DnsFlushResolverCache exception: {ex.Message}");
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ipconfig",
                    Arguments = "/flushdns",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(2000);
            }
            catch { }
        }

        public WireGuardCliService()
        {
            DiscoverExecutables();
        }

        public bool IsWireGuardInstalled => !string.IsNullOrEmpty(_wireguardExePath) || !string.IsNullOrEmpty(_wgExePath);
        public bool IsAmneziaWgInstalled => !string.IsNullOrEmpty(_amneziaWgExePath) || !string.IsNullOrEmpty(_awgExePath);
        public bool IsInstalled => IsWireGuardInstalled || IsAmneziaWgInstalled;
        public string? WireGuardExePath => _wireguardExePath;
        public string? WgExePath => _wgExePath;
        public string? AmneziaWgExePath => _amneziaWgExePath;
        public string? AwgExePath => _awgExePath;

        public string? GetManagerExePath(string? interfaceName = null)
        {
            if (!string.IsNullOrWhiteSpace(interfaceName) && ResolveBackend(interfaceName) == TunnelBackend.AmneziaWG)
            {
                return _amneziaWgExePath;
            }
            return _wireguardExePath ?? _amneziaWgExePath;
        }

        private void DiscoverExecutables()
        {
            string[] wgDirs = new[]
            {
                @"C:\Program Files\WireGuard",
                @"C:\Program Files (x86)\WireGuard",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard"),
                AppDomain.CurrentDomain.BaseDirectory
            };

            foreach (var dir in wgDirs)
            {
                if (Directory.Exists(dir))
                {
                    string wgExe = Path.Combine(dir, "wg.exe");
                    string wireguardExe = Path.Combine(dir, "wireguard.exe");

                    if (File.Exists(wgExe) && _wgExePath == null)
                    {
                        _wgExePath = wgExe;
                    }
                    if (File.Exists(wireguardExe) && _wireguardExePath == null)
                    {
                        _wireguardExePath = wireguardExe;
                    }
                }
            }

            if (_wgExePath == null) _wgExePath = FindInPath("wg.exe");
            if (_wireguardExePath == null) _wireguardExePath = FindInPath("wireguard.exe");

            string[] awgDirs = new[]
            {
                @"C:\Program Files\AmneziaWG",
                @"C:\Program Files (x86)\AmneziaWG",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AmneziaWG"),
                AppDomain.CurrentDomain.BaseDirectory
            };

            foreach (var dir in awgDirs)
            {
                if (Directory.Exists(dir))
                {
                    string awgExe = Path.Combine(dir, "awg.exe");
                    string amneziawgExe = Path.Combine(dir, "amneziawg.exe");

                    if (File.Exists(awgExe) && _awgExePath == null)
                    {
                        _awgExePath = awgExe;
                    }
                    if (File.Exists(amneziawgExe) && _amneziaWgExePath == null)
                    {
                        _amneziaWgExePath = amneziawgExe;
                    }
                }
            }

            if (_awgExePath == null) _awgExePath = FindInPath("awg.exe");
            if (_amneziaWgExePath == null) _amneziaWgExePath = FindInPath("amneziawg.exe");

            if (IsAmneziaWgInstalled)
            {
                LoggingService.Instance.Info("WireGuardCli",
                    $"Executables Discovered: wireguard.exe='{_wireguardExePath}', wg.exe='{_wgExePath}', amneziawg.exe='{_amneziaWgExePath}', awg.exe='{_awgExePath}'");
            }
            else
            {
                LoggingService.Instance.Info("WireGuardCli",
                    $"Executables Discovered: wireguard.exe='{_wireguardExePath}', wg.exe='{_wgExePath}'");
            }
        }

        private string? FindInPath(string filename)
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;

            foreach (var path in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string fullPath = Path.Combine(path.Trim(), filename);
                    if (File.Exists(fullPath)) return fullPath;
                }
                catch { }
            }
            return null;
        }

        public static bool IsAmneziaWgConfigFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

            if (path.StartsWith(AmneziaWgDpapiDir, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (path.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                bool inInterfaceSection = false;
                foreach (var rawLine in File.ReadLines(path).Take(80))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                    {
                        continue;
                    }

                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        inInterfaceSection = line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }

                    if (!inInterfaceSection) continue;

                    int eqIdx = line.IndexOf('=');
                    if (eqIdx > 0)
                    {
                        string key = line.Substring(0, eqIdx).Trim();
                        if (AmneziaWgConfigKeys.Contains(key))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        public TunnelBackend ResolveBackend(string interfaceName, string? configPath = null)
        {
            // Fast-path: zero behavior change when AmneziaWG is not installed
            if (!IsAmneziaWgInstalled)
            {
                return TunnelBackend.WireGuard;
            }

            // 0. Honor explicit per-tunnel user override ("wireguard" or "amneziawg")
            if (!string.IsNullOrWhiteSpace(interfaceName))
            {
                try
                {
                    var config = ConfigManager.Instance.Config;
                    if (config.Tunnels.TryGetValue(interfaceName.Trim(), out var profile) &&
                        !string.IsNullOrWhiteSpace(profile.Backend))
                    {
                        if (profile.Backend.Equals("amneziawg", StringComparison.OrdinalIgnoreCase))
                        {
                            return TunnelBackend.AmneziaWG;
                        }
                        if (profile.Backend.Equals("wireguard", StringComparison.OrdinalIgnoreCase))
                        {
                            return TunnelBackend.WireGuard;
                        }
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(interfaceName))
            {
                // 1. Check installed Windows tunnel services in SCM (authoritative)
                try
                {
                    var services = ServiceController.GetServices();
                    string wgSvc = WireGuardServicePrefix + interfaceName;
                    string awgSvc = AmneziaWgServicePrefix + interfaceName;

                    bool hasAwg = services.Any(s => s.ServiceName.Equals(awgSvc, StringComparison.OrdinalIgnoreCase));
                    bool hasWg = services.Any(s => s.ServiceName.Equals(wgSvc, StringComparison.OrdinalIgnoreCase));

                    if (hasAwg && !hasWg) return TunnelBackend.AmneziaWG;
                    if (hasWg && !hasAwg) return TunnelBackend.WireGuard;
                    if (hasAwg && hasWg)
                    {
                        bool awgRunning = services.Any(s => s.ServiceName.Equals(awgSvc, StringComparison.OrdinalIgnoreCase) &&
                            (s.Status == ServiceControllerStatus.Running || s.Status == ServiceControllerStatus.StartPending));
                        if (awgRunning) return TunnelBackend.AmneziaWG;
                    }
                }
                catch { }
            }

            // 2. Inspect explicit config path if provided
            if (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
            {
                if (IsAmneziaWgConfigFile(configPath))
                {
                    return TunnelBackend.AmneziaWG;
                }
                if (configPath.StartsWith(WireGuardDpapiDir, StringComparison.OrdinalIgnoreCase))
                {
                    return TunnelBackend.WireGuard;
                }
            }

            // 3. Check DPAPI config directories
            if (!string.IsNullOrWhiteSpace(interfaceName))
            {
                string awgDpapi = Path.Combine(AmneziaWgDpapiDir, $"{interfaceName}.conf.dpapi");
                string wgDpapi = Path.Combine(WireGuardDpapiDir, $"{interfaceName}.conf.dpapi");
                bool awgDpapiExists = File.Exists(awgDpapi);
                bool wgDpapiExists = File.Exists(wgDpapi);

                if (awgDpapiExists && !wgDpapiExists) return TunnelBackend.AmneziaWG;
                if (wgDpapiExists && !awgDpapiExists) return TunnelBackend.WireGuard;

                // 4. Inspect resolved plaintext .conf file for AmneziaWG-only keys (Jc/S1-S4/H1-H4/I1-I5)
                string? resolvedConf = ResolvePlaintextConfigPath(interfaceName);
                if (IsAmneziaWgConfigFile(resolvedConf))
                {
                    return TunnelBackend.AmneziaWG;
                }
            }

            // 5. Fallback: prefer WireGuard if installed, otherwise AmneziaWG
            return IsWireGuardInstalled ? TunnelBackend.WireGuard : TunnelBackend.AmneziaWG;
        }

        public string GetServiceName(string interfaceName) => GetServiceName(interfaceName, ResolveBackend(interfaceName));

        public string GetServiceName(string interfaceName, TunnelBackend backend) =>
            backend == TunnelBackend.AmneziaWG
                ? $"{AmneziaWgServicePrefix}{interfaceName}"
                : $"{WireGuardServicePrefix}{interfaceName}";

        private static string? RunWgWithTimeout(string wgExePath, string arguments, int timeoutMs = 3000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = wgExePath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch { }
                LoggingService.Instance.Warning("WireGuardCli", $"{Path.GetFileName(wgExePath)} timed out after {timeoutMs}ms (args: {arguments}); terminated hung process.");
                return null;
            }

            return stdoutTask.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Queries wg.exe for actively running interfaces in the kernel.
        /// </summary>
        public List<string> GetActiveInterfaceNames()
        {
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(_wgExePath))
            {
                try
                {
                    string? output = RunWgWithTimeout(_wgExePath, "show interfaces", 3000);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        var names = output.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var n in names)
                        {
                            string trimmed = n.Trim();
                            if (IsValidInterfaceName(trimmed))
                            {
                                active.Add(trimmed);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WireGuardCli", "GetActiveInterfaceNames failed", ex);
                }
            }

            if (!string.IsNullOrEmpty(_awgExePath))
            {
                try
                {
                    string? output = RunWgWithTimeout(_awgExePath, "show interfaces", 3000);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        var names = output.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var n in names)
                        {
                            string trimmed = n.Trim();
                            if (IsValidInterfaceName(trimmed))
                            {
                                active.Add(trimmed);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WireGuardCli", "GetActiveInterfaceNames (awg.exe) failed", ex);
                }
            }

            // 2. Also check running WireGuard / AmneziaWG tunnel services in SCM
            try
            {
                var services = ServiceController.GetServices();
                foreach (var s in services)
                {
                    if (s.Status != ServiceControllerStatus.Running) continue;

                    string? tunnelName = ExtractTunnelNameFromService(s.ServiceName);
                    if (tunnelName != null && IsValidInterfaceName(tunnelName))
                    {
                        active.Add(tunnelName);
                    }
                }
            }
            catch { }

            // 3. Fallback: check Wintun network adapters that are UP and valid by spec
            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var ni in interfaces)
                {
                    if (ni.OperationalStatus == OperationalStatus.Up &&
                        (ni.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                         ni.Description.Contains("AmneziaWG", StringComparison.OrdinalIgnoreCase) ||
                         ni.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (IsValidInterfaceName(ni.Name))
                        {
                            active.Add(ni.Name);
                        }
                    }
                }
            }
            catch { }

            return active.ToList();
        }

        private static string? ExtractTunnelNameFromService(string serviceName)
        {
            if (serviceName.StartsWith(WireGuardServicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return serviceName.Substring(WireGuardServicePrefix.Length);
            }
            if (serviceName.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return serviceName.Substring(AmneziaWgServicePrefix.Length);
            }
            return null;
        }

        /// <summary>
        /// Returns all available tunnels from running interfaces, installed services, and detected .conf files.
        /// </summary>
        public List<string> GetDiscoveredTunnelNames()
        {
            var tunnels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Active interfaces
            foreach (var act in GetActiveInterfaceNames())
            {
                if (IsValidInterfaceName(act))
                {
                    tunnels.Add(act);
                }
            }

            // 2. Running or installed tunnel services (WireGuard & AmneziaWG)
            try
            {
                var services = ServiceController.GetServices();
                foreach (var s in services)
                {
                    string? name = ExtractTunnelNameFromService(s.ServiceName);
                    if (name != null && IsValidInterfaceName(name))
                    {
                        tunnels.Add(name);
                    }
                }
            }
            catch { }

            // 3. Scan common folders for .conf files (Downloads, Desktop, Documents, App Directory)
            var candidateFolders = new List<string>
            {
                AppDomain.CurrentDomain.BaseDirectory,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };

            foreach (var folder in candidateFolders)
            {
                try
                {
                    if (Directory.Exists(folder))
                    {
                        foreach (var file in Directory.GetFiles(folder, "*.conf", SearchOption.TopDirectoryOnly))
                        {
                            string name = Path.GetFileNameWithoutExtension(file);
                            if (IsValidInterfaceName(name))
                            {
                                // Sanity check: Ensure candidate file contains valid [Interface] header
                                try
                                {
                                    var firstLines = File.ReadLines(file).Take(15);
                                    if (firstLines.Any(l => l.Trim().StartsWith("[Interface]", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        tunnels.Add(name);
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }
            }

            // 4. Check DPAPI configs if accessible (WireGuard & AmneziaWG)
            string[] dpapiDirs = IsAmneziaWgInstalled
                ? new[] { WireGuardDpapiDir, AmneziaWgDpapiDir }
                : new[] { WireGuardDpapiDir };

            foreach (var configDir in dpapiDirs)
            {
                try
                {
                    if (Directory.Exists(configDir))
                    {
                        foreach (var file in Directory.GetFiles(configDir, "*.conf.dpapi"))
                        {
                            string name = Path.GetFileNameWithoutExtension(file);
                            if (name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
                            {
                                name = Path.GetFileNameWithoutExtension(name);
                            }
                            if (IsValidInterfaceName(name))
                            {
                                tunnels.Add(name);
                            }
                        }
                    }
                }
                catch { }
            }

            LoggingService.Instance.Debug("WireGuardCli", $"Discovered tunnels: {string.Join(", ", tunnels)}");
            return tunnels.ToList();
        }

        private static string? ResolvePlaintextConfigPath(string interfaceName)
        {
            var candidatePaths = new List<string>
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"{interfaceName}.conf"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", $"{interfaceName}.conf"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"{interfaceName}.conf"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"{interfaceName}.conf")
            };

            foreach (var path in candidatePaths)
            {
                try
                {
                    if (File.Exists(path)) return path;
                }
                catch { }
            }

            try
            {
                string dlFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(dlFolder))
                {
                    var match = Directory.GetFiles(dlFolder, "*.conf")
                        .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(interfaceName, StringComparison.OrdinalIgnoreCase));
                    if (match != null) return match;
                }
            }
            catch { }

            return null;
        }

        public string? ResolveConfigPath(string interfaceName, string? suggestedPath = null, TunnelBackend? preferredBackend = null)
        {
            if (!string.IsNullOrEmpty(suggestedPath) && File.Exists(suggestedPath))
            {
                return suggestedPath;
            }

            string? plaintext = ResolvePlaintextConfigPath(interfaceName);
            if (!string.IsNullOrEmpty(plaintext))
            {
                return plaintext;
            }

            var dpapiCandidates = new List<string>();
            if (preferredBackend == TunnelBackend.AmneziaWG)
            {
                dpapiCandidates.Add(Path.Combine(AmneziaWgDpapiDir, $"{interfaceName}.conf.dpapi"));
                dpapiCandidates.Add(Path.Combine(WireGuardDpapiDir, $"{interfaceName}.conf.dpapi"));
            }
            else
            {
                dpapiCandidates.Add(Path.Combine(WireGuardDpapiDir, $"{interfaceName}.conf.dpapi"));
                if (IsAmneziaWgInstalled)
                {
                    dpapiCandidates.Add(Path.Combine(AmneziaWgDpapiDir, $"{interfaceName}.conf.dpapi"));
                }
            }

            foreach (var path in dpapiCandidates)
            {
                try
                {
                    if (File.Exists(path)) return path;
                }
                catch { }
            }

            return null;
        }

        public bool IsTunnelServiceRunning(string interfaceName)
        {
            if (string.IsNullOrWhiteSpace(interfaceName)) return false;

            // Check Windows service directly first (fastest, targeted SCM query, 0 subprocess churn)
            string configuredService = GetServiceName(interfaceName);
            bool sawStoppedService = false;
            try
            {
                using var sc = new ServiceController(configuredService);
                if (sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending)
                {
                    return true;
                }
                if (sc.Status == ServiceControllerStatus.Stopped || sc.Status == ServiceControllerStatus.StopPending)
                {
                    sawStoppedService = true;
                }
            }
            catch { }

            // If AmneziaWG is installed, also check the opposite backend's service in case the user just switched engines
            if (IsAmneziaWgInstalled)
            {
                string altService = configuredService.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase)
                    ? $"{WireGuardServicePrefix}{interfaceName}"
                    : $"{AmneziaWgServicePrefix}{interfaceName}";
                try
                {
                    using var altSc = new ServiceController(altService);
                    if (altSc.Status == ServiceControllerStatus.Running || altSc.Status == ServiceControllerStatus.StartPending)
                    {
                        return true;
                    }
                }
                catch { }
            }

            if (sawStoppedService)
            {
                return false;
            }

            // Check active kernel interface fallback only if SCM check failed/unavailable
            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                return interfaces.Any(ni =>
                    ni.OperationalStatus == OperationalStatus.Up &&
                    string.Equals(ni.Name, interfaceName, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> StartTunnelAsync(string interfaceName, string? configPath = null)
        {
            if (!IsValidInterfaceName(interfaceName) || !IsInstalled)
            {
                LoggingService.Instance.Warning("WireGuardCli", $"Cannot start tunnel: Interface='{interfaceName}' is invalid or WireGuard is not installed.");
                return false;
            }

            await _tunnelOperationLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        var backend = ResolveBackend(interfaceName, configPath);
                        string serviceName = GetServiceName(interfaceName, backend);
                        LoggingService.Instance.Info("WireGuardCli", $"Attempting to start tunnel '{interfaceName}' (Backend: {backend}, Service: {serviceName})...");

                        // 0. Enforce single-installed-tunnel invariant (matches official WireGuard GUI):
                        // Uninstall any OTHER WireGuardTunnel$ / AmneziaWGTunnel$ services so conflicting
                        // Automatic-start services can never collide or deadlock WireGuardNT in StartPending.
                        ServiceController? existingService = null;
                        try
                        {
                            var services = ServiceController.GetServices();
                            var otherTunnelServices = services
                                .Where(s => ExtractTunnelNameFromService(s.ServiceName) != null &&
                                            !string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase))
                                .ToList();

                            foreach (var other in otherTunnelServices)
                            {
                                using (other)
                                {
                                    LoggingService.Instance.Info("WireGuardCli",
                                        $"Uninstalling conflicting tunnel service '{other.ServiceName}' before starting '{serviceName}'...");
                                    UninstallTunnelServiceCore(other.ServiceName);
                                }
                            }

                            // Re-query target service after any uninstalls
                            existingService = otherTunnelServices.Count > 0
                                ? ServiceController.GetServices().FirstOrDefault(s => string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase))
                                : services.FirstOrDefault(s => string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
                        }
                        catch (Exception ex)
                        {
                            LoggingService.Instance.Debug("WireGuardCli", $"Service enumeration failed: {ex.Message}");
                        }

                        if (existingService != null)
                        {
                            using (existingService)
                            {
                                if (existingService.Status == ServiceControllerStatus.Running)
                                {
                                    LoggingService.Instance.Info("WireGuardCli", $"Tunnel service '{serviceName}' is already running.");
                                    return true;
                                }

                                if (existingService.Status == ServiceControllerStatus.StartPending)
                                {
                                    LoggingService.Instance.Info("WireGuardCli", $"Tunnel service '{serviceName}' is already in StartPending state. Waiting up to 8s...");
                                    try
                                    {
                                        existingService.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
                                        LoggingService.Instance.Success("WireGuardCli", $"Tunnel service '{serviceName}' reached Running state.");
                                        return true;
                                    }
                                    catch (Exception ex)
                                    {
                                        LoggingService.Instance.Warning("WireGuardCli", $"Wait for StartPending timed out ({ex.Message}).");
                                        return existingService.Status == ServiceControllerStatus.Running;
                                    }
                                }

                                if (existingService.Status == ServiceControllerStatus.StopPending)
                                {
                                    LoggingService.Instance.Info("WireGuardCli", $"Tunnel service '{serviceName}' is in StopPending state. Waiting up to 8s for stop to complete before starting...");
                                    try
                                    {
                                        existingService.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                                    }
                                    catch (Exception ex)
                                    {
                                        LoggingService.Instance.Warning("WireGuardCli", $"Wait for StopPending timed out ({ex.Message}).");
                                    }
                                }

                                try
                                {
                                    existingService.Refresh();
                                    if (existingService.Status == ServiceControllerStatus.Stopped)
                                    {
                                        LoggingService.Instance.Info("WireGuardCli", $"Starting existing service '{serviceName}'...");
                                        existingService.Start();
                                        existingService.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
                                        LoggingService.Instance.Success("WireGuardCli", $"Tunnel service '{serviceName}' started successfully.");
                                        return true;
                                    }
                                    else if (existingService.Status == ServiceControllerStatus.Running)
                                    {
                                        return true;
                                    }
                                    else
                                    {
                                        LoggingService.Instance.Warning("WireGuardCli", $"Existing service '{serviceName}' could not be started (Current status: {existingService.Status}).");
                                        return false;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    LoggingService.Instance.Warning("WireGuardCli", $"Existing service start attempt failed: {ex.Message}");
                                    // Service already exists in SCM; do NOT fall through to /installtunnelservice
                                    return false;
                                }
                            }
                        }

                        // 2. Service does not exist yet; find configuration file to install it
                        string? managerExe = backend == TunnelBackend.AmneziaWG ? _amneziaWgExePath : _wireguardExePath;
                        if (!string.IsNullOrEmpty(managerExe))
                        {
                            string? targetConfig = ResolveConfigPath(interfaceName, configPath, backend);

                            if (string.IsNullOrEmpty(targetConfig) || !File.Exists(targetConfig))
                            {
                                LoggingService.Instance.Error("WireGuardCli", 
                                    $"No configuration (.conf) file found for '{interfaceName}'. Please select a valid config in Settings.");
                                return false;
                            }

                            LoggingService.Instance.Info("WireGuardCli", 
                                $"Installing {backend} tunnel service using '{targetConfig}'...");

                            var psi = new ProcessStartInfo
                            {
                                FileName = managerExe,
                                Arguments = $"/installtunnelservice \"{targetConfig}\"",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            };
                            using var proc = Process.Start(psi);
                            proc?.WaitForExit(8000);

                            bool running = IsTunnelServiceRunning(interfaceName);
                            if (running)
                            {
                                LoggingService.Instance.Success("WireGuardCli", $"Tunnel '{interfaceName}' ({backend}) installed and running.");
                            }
                            else
                            {
                                LoggingService.Instance.Warning("WireGuardCli", $"Install completed but service is not running for '{interfaceName}'.");
                            }
                            return running;
                        }
                        else
                        {
                            LoggingService.Instance.Error("WireGuardCli",
                                $"Required executable for {backend} backend was not found; cannot install tunnel '{interfaceName}'.");
                        }
                    }
                    catch (Exception ex)
                    {
                        LoggingService.Instance.Error("WireGuardCli", $"StartTunnel failed for '{interfaceName}'", ex);
                    }
                    return false;
                });
            }
            finally
            {
                _tunnelOperationLock.Release();
            }
        }

        private void UninstallTunnelServiceCore(string serviceName)
        {
            string? tunnelName = ExtractTunnelNameFromService(serviceName);
            bool isAwg = serviceName.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase);
            string? managerExe = isAwg ? _amneziaWgExePath : _wireguardExePath;

            if (!string.IsNullOrEmpty(managerExe) && !string.IsNullOrEmpty(tunnelName))
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = managerExe,
                        Arguments = $"/uninstalltunnelservice \"{tunnelName}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = Process.Start(psi);
                    proc?.WaitForExit(8000);
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Debug("WireGuardCli", $"/uninstalltunnelservice failed for '{tunnelName}': {ex.Message}");
                }
            }

            // Fallback cleanup if the service entry is still present in SCM
            try
            {
                bool stillExists = ServiceController.GetServices()
                    .Any(s => string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
                if (stillExists)
                {
                    ForceKillServiceProcess(serviceName);
                    var psi = new ProcessStartInfo
                    {
                        FileName = "sc.exe",
                        Arguments = $"delete \"{serviceName}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = Process.Start(psi);
                    proc?.WaitForExit(3000);
                }
            }
            catch { }
        }

        public async Task<int> UninstallAllTunnelServicesAsync()
        {
            await _tunnelOperationLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    int removed = 0;
                    try
                    {
                        LoggingService.Instance.Warning("WireGuardCli", "Troubleshooting reset: uninstalling all WireGuard/AmneziaWG tunnel services...");
                        var services = ServiceController.GetServices();
                        var tunnelServices = services
                            .Where(s => ExtractTunnelNameFromService(s.ServiceName) != null)
                            .ToList();

                        foreach (var svc in tunnelServices)
                        {
                            using (svc)
                            {
                                LoggingService.Instance.Info("WireGuardCli", $"Uninstalling tunnel service '{svc.ServiceName}'...");
                                UninstallTunnelServiceCore(svc.ServiceName);
                                removed++;
                            }
                        }

                        FlushDnsCache();
                        LoggingService.Instance.Success("WireGuardCli", $"Tunnel service reset complete ({removed} service(s) uninstalled).");
                    }
                    catch (Exception ex)
                    {
                        LoggingService.Instance.Error("WireGuardCli", "UninstallAllTunnelServicesAsync failed", ex);
                    }
                    return removed;
                });
            }
            finally
            {
                _tunnelOperationLock.Release();
            }
        }

        public async Task<bool> StopTunnelAsync(string interfaceName)
        {
            if (!IsValidInterfaceName(interfaceName) || !IsInstalled) return false;

            await _tunnelOperationLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        string configuredService = GetServiceName(interfaceName);
                        ServiceController? existingService = null;
                        string serviceName = configuredService;
                        try
                        {
                            var services = ServiceController.GetServices();
                            existingService = services.FirstOrDefault(s => string.Equals(s.ServiceName, configuredService, StringComparison.OrdinalIgnoreCase));
                            if (existingService == null)
                            {
                                // Fallback: if the user just switched backends (WireGuard <-> AmneziaWG),
                                // locate the currently installed opposite-backend service for this tunnel.
                                string altService = configuredService.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase)
                                    ? $"{WireGuardServicePrefix}{interfaceName}"
                                    : $"{AmneziaWgServicePrefix}{interfaceName}";
                                existingService = services.FirstOrDefault(s => string.Equals(s.ServiceName, altService, StringComparison.OrdinalIgnoreCase));
                                if (existingService != null)
                                {
                                    serviceName = existingService.ServiceName;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LoggingService.Instance.Debug("WireGuardCli", $"Service lookup exception: {ex.Message}");
                        }

                        LoggingService.Instance.Info("WireGuardCli", $"Attempting to stop tunnel '{interfaceName}' (Service: {serviceName})...");

                        if (existingService == null)
                        {
                            if (!IsTunnelServiceRunning(interfaceName))
                            {
                                LoggingService.Instance.Info("WireGuardCli", 
                                    $"Service '{serviceName}' does not exist as an installed Windows service. Nothing to stop/uninstall.");
                                FlushDnsCache();
                                return true;
                            }
                            else
                            {
                                LoggingService.Instance.Info("WireGuardCli", 
                                    $"Service '{serviceName}' does not exist, but tunnel interface is active. Proceeding to cleanup.");
                            }
                        }
                        else
                        {
                            using (existingService)
                            {
                                if (existingService.Status == ServiceControllerStatus.Stopped)
                                {
                                    LoggingService.Instance.Info("WireGuardCli", $"Service '{serviceName}' is already stopped.");
                                }
                                else if (existingService.Status == ServiceControllerStatus.StopPending)
                                {
                                    LoggingService.Instance.Info("WireGuardCli", 
                                        $"Service '{serviceName}' is already in StopPending state. Waiting up to 8s for graceful completion...");
                                    try
                                    {
                                        existingService.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                                        LoggingService.Instance.Success("WireGuardCli", $"Service '{serviceName}' completed stop.");
                                    }
                                    catch (Exception ex)
                                    {
                                        LoggingService.Instance.Warning("WireGuardCli", 
                                            $"Service '{serviceName}' StopPending wait timed out ({ex.Message}). Escalating to force-kill...");
                                        ForceKillServiceProcess(serviceName);
                                    }
                                }
                                else if (existingService.CanStop)
                                {
                                    try
                                    {
                                        LoggingService.Instance.Info("WireGuardCli", $"Stopping service '{serviceName}'...");
                                        existingService.Stop();
                                        existingService.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                                        LoggingService.Instance.Success("WireGuardCli", $"Service '{serviceName}' stopped.");
                                    }
                                    catch (Exception ex)
                                    {
                                        LoggingService.Instance.Warning("WireGuardCli", 
                                            $"Service '{serviceName}' graceful stop timed out or failed: {ex.Message}. Escalating to force-kill...");
                                        ForceKillServiceProcess(serviceName);
                                    }
                                }
                                else
                                {
                                    LoggingService.Instance.Warning("WireGuardCli", 
                                        $"Service '{serviceName}' cannot stop gracefully (Status: {existingService.Status}). Force-terminating...");
                                    ForceKillServiceProcess(serviceName);
                                }
                            }
                        }

                        // Allow NDIS and Wintun driver up to 1000ms to finish unregistering the virtual adapter in-memory (no wg.exe subprocess churn)
                        for (int i = 0; i < 10; i++)
                        {
                            bool adapterPresent = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                                .Any(ni => string.Equals(ni.Name, interfaceName, StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(ni.Description, interfaceName, StringComparison.OrdinalIgnoreCase));
                            if (!adapterPresent) break;
                            Thread.Sleep(100);
                        }

                        // Check if service is STILL running / hung in SCM after stop/kill attempts
                        bool isStillRunning = false;
                        try
                        {
                            using var verifySc = new ServiceController(serviceName);
                            isStillRunning = (verifySc.Status == ServiceControllerStatus.Running || verifySc.Status == ServiceControllerStatus.StartPending);
                        }
                        catch { }

                        // ONLY perform service deletion if the service process is STILL running/hung after all stop/kill attempts
                        if (isStillRunning)
                        {
                            LoggingService.Instance.Warning("WireGuardCli", 
                                $"Service '{serviceName}' still active after stop/kill attempts. Removing stuck service entry...");

                            try
                            {
                                var psi = new ProcessStartInfo
                                {
                                    FileName = "sc.exe",
                                    Arguments = $"delete \"{serviceName}\"",
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                };
                                using var proc = Process.Start(psi);
                                proc?.WaitForExit(3000);
                            }
                            catch { }

                            ForceKillServiceProcess(serviceName);
                        }
                        else if (existingService != null)
                        {
                            // Prevent Windows SCM from auto-starting a stopped/paused/bypassed tunnel on boot
                            SetServiceStartTypeManual(serviceName);
                        }

                        FlushDnsCache();
                        bool stopped = !IsTunnelServiceRunning(interfaceName);
                        LoggingService.Instance.Info("WireGuardCli", $"Tunnel '{interfaceName}' stop result: Stopped={stopped}");
                        return stopped;
                    }
                    catch (Exception ex)
                    {
                        LoggingService.Instance.Error("WireGuardCli", $"StopTunnel failed for '{interfaceName}'", ex);
                    }
                    return false;
                });
            }
            finally
            {
                _tunnelOperationLock.Release();
            }
        }

        private static void SetServiceStartTypeManual(string serviceName)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"config \"{serviceName}\" start= demand",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc != null && proc.WaitForExit(3000) && proc.ExitCode == 0)
                {
                    LoggingService.Instance.Debug("WireGuardCli", $"Set service '{serviceName}' StartType to Manual (demand).");
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Debug("WireGuardCli", $"Failed to set Manual StartType for '{serviceName}': {ex.Message}");
            }
        }

        public async Task<bool> ForceStopTunnelAsync(string interfaceName)
        {
            if (!IsValidInterfaceName(interfaceName) || !IsInstalled) return false;

            return await Task.Run(() =>
            {
                try
                {
                    var services = System.ServiceProcess.ServiceController.GetServices();
                    string configuredService = GetServiceName(interfaceName);
                    string altService = configuredService.StartsWith(AmneziaWgServicePrefix, StringComparison.OrdinalIgnoreCase)
                        ? $"{WireGuardServicePrefix}{interfaceName}"
                        : $"{AmneziaWgServicePrefix}{interfaceName}";

                    var matchingServices = services
                        .Where(s => s.ServiceName.Equals(configuredService, StringComparison.OrdinalIgnoreCase) ||
                                    s.ServiceName.Equals(altService, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (matchingServices.Count == 0)
                    {
                        LoggingService.Instance.Warning("WireGuardCli", $"ForceStopTunnelAsync invoked for '{interfaceName}' (Service: {configuredService})");
                        ForceKillServiceProcess(configuredService);
                    }
                    else
                    {
                        foreach (var svc in matchingServices)
                        {
                            using (svc)
                            {
                                LoggingService.Instance.Warning("WireGuardCli", $"ForceStopTunnelAsync invoked for '{interfaceName}' (Service: {svc.ServiceName})");
                                UninstallTunnelServiceCore(svc.ServiceName);
                            }
                        }
                    }

                    FlushDnsCache();
                    return !IsTunnelServiceRunning(interfaceName);
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WireGuardCli", $"ForceStopTunnelAsync failed for '{interfaceName}'", ex);
                    return false;
                }
            });
        }

        public async Task<bool> StopAllTunnelsAsync(bool killWireguardUi = false)
        {
            return await Task.Run(() =>
            {
                try
                {
                    LoggingService.Instance.Info("WireGuardCli", "Executing StopAllTunnelsAsync for all WireGuard/AmneziaWG tunnels (Hard Reset)...");
                    var services = ServiceController.GetServices();
                    var tunnelServices = services.Where(s => ExtractTunnelNameFromService(s.ServiceName) != null).ToList();

                    foreach (var s in tunnelServices)
                    {
                        try
                        {
                            string? interfaceName = ExtractTunnelNameFromService(s.ServiceName);
                            if (interfaceName != null)
                            {
                                LoggingService.Instance.Warning("WireGuardCli", $"Hard stopping '{interfaceName}' ({s.ServiceName})...");
                                ForceStopTunnelAsync(interfaceName).GetAwaiter().GetResult();
                            }
                        }
                        catch { }
                    }

                    // Sweep any lingering wireguard / amneziawg service processes globally
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = "taskkill",
                            Arguments = "/F /FI \"SERVICES eq WireGuardTunnel*\"",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using var tk = Process.Start(psi);
                        tk?.WaitForExit(3000);
                        
                        // Also obliterate the main WireGuard UI manager (wireguard.exe) and wg.exe
                        using var tkUi = Process.Start(new ProcessStartInfo
                        {
                            FileName = "taskkill",
                            Arguments = killWireguardUi ? "/F /IM wireguard.exe /IM wg.exe" : "/F /IM wg.exe",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        tkUi?.WaitForExit(3000);

                        if (IsAmneziaWgInstalled)
                        {
                            using var tkAwgSvc = Process.Start(new ProcessStartInfo
                            {
                                FileName = "taskkill",
                                Arguments = "/F /FI \"SERVICES eq AmneziaWGTunnel*\"",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                            tkAwgSvc?.WaitForExit(3000);

                            using var tkAwgUi = Process.Start(new ProcessStartInfo
                            {
                                FileName = "taskkill",
                                Arguments = killWireguardUi ? "/F /IM amneziawg.exe /IM awg.exe" : "/F /IM awg.exe",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                            tkAwgUi?.WaitForExit(3000);
                        }
                    }
                    catch { }

                    FlushDnsCache();
                    return true;
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WireGuardCli", "StopAllTunnelsAsync error", ex);
                    return false;
                }
            });
        }

        public async Task<WireGuardTunnelInfo> GetTunnelDetailsAsync(string interfaceName)
        {
            var backend = ResolveBackend(interfaceName);
            var info = new WireGuardTunnelInfo
            {
                InterfaceName = interfaceName,
                Backend = backend,
                IsActive = IsTunnelServiceRunning(interfaceName)
            };

            string? cliExe = backend == TunnelBackend.AmneziaWG ? _awgExePath : _wgExePath;
            if (string.IsNullOrEmpty(cliExe) || !IsValidInterfaceName(interfaceName) || !info.IsActive)
            {
                return info;
            }

            return await Task.Run(() =>
            {
                try
                {
                    string? output = RunWgWithTimeout(cliExe, $"show \"{interfaceName}\" dump", 3000);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        // Line 0 is Interface dump: private-key public-key listen-port fwmark
                        // Line 1+ is Peer dump: public-key preshared-key endpoint allowed-ips latest-handshake rx-bytes tx-bytes keepalive
                        foreach (var line in lines.Skip(1))
                        {
                            var parts = line.Split('\t');
                            if (parts.Length >= 7)
                            {
                                info.Endpoint = parts[2];
                                info.AllowedIps = parts[3];

                                if (long.TryParse(parts[4], out long epoch) && epoch > 0)
                                {
                                    info.LatestHandshakeUtc = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;
                                }

                                if (long.TryParse(parts[5], out long rx)) info.TransferRxBytes += rx;
                                if (long.TryParse(parts[6], out long tx)) info.TransferTxBytes += tx;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Debug("WireGuardCli", $"GetTunnelDetails failed for '{interfaceName}': {ex.Message}");
                }
                return info;
            });
        }

        public async Task<DateTime?> GetLatestHandshakeUtcAsync(string interfaceName)
        {
            var details = await GetTunnelDetailsAsync(interfaceName);
            return details.LatestHandshakeUtc;
        }

        public async Task<bool> SetSplitTunnelAllowedIpsAsync(string interfaceName, string allowedIps)
        {
            var backend = ResolveBackend(interfaceName);
            string? cliExe = backend == TunnelBackend.AmneziaWG ? _awgExePath : _wgExePath;

            if (string.IsNullOrEmpty(cliExe) || !IsValidInterfaceName(interfaceName) || 
                string.IsNullOrWhiteSpace(allowedIps) || !AllowedIpsRegex.IsMatch(allowedIps))
            {
                LoggingService.Instance.Warning("WireGuardCli", $"SetSplitTunnelAllowedIps invalid arguments: Interface='{interfaceName}', Backend='{backend}', AllowedIPs='{allowedIps}'");
                return false;
            }

            return await Task.Run(() =>
            {
                try
                {
                    string? peersOutput = RunWgWithTimeout(cliExe, $"show \"{interfaceName}\" peers", 3000);
                    string peerKey = peersOutput?
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault()?.Trim() ?? string.Empty;

                    if (string.IsNullOrEmpty(peerKey)) return false;

                    var setPsi = new ProcessStartInfo
                    {
                        FileName = cliExe,
                        Arguments = $"set \"{interfaceName}\" peer \"{peerKey}\" allowed-ips {allowedIps}",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using var setProc = Process.Start(setPsi);
                    setProc?.WaitForExit(3000);
                    bool ok = setProc?.ExitCode == 0;
                    LoggingService.Instance.Info("WireGuardCli", $"SetSplitTunnelAllowedIps for '{interfaceName}' returned: {ok}");
                    return ok;
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("WireGuardCli", "SetSplitTunnelAllowedIps failed", ex);
                    return false;
                }
            });
        }

        public string GetDefaultAllowedIps(string interfaceName, string? configPath = null)
        {
            try
            {
                // 1. Try reading from active interface if running
                if (IsTunnelServiceRunning(interfaceName))
                {
                    var details = GetTunnelDetailsAsync(interfaceName).GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(details.AllowedIps))
                    {
                        return details.AllowedIps;
                    }
                }

                // 2. Try parsing from .conf file
                string? resolvedPath = ResolveConfigPath(interfaceName, configPath);
                if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
                {
                    var lines = File.ReadAllLines(resolvedPath);
                    foreach (var line in lines)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("AllowedIPs", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = trimmed.Split('=', 2);
                            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                            {
                                return parts[1].Trim();
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Debug("WireGuardCli", $"GetDefaultAllowedIps check exception: {ex.Message}");
            }

            return "0.0.0.0/0, ::/0";
        }
    }
}




