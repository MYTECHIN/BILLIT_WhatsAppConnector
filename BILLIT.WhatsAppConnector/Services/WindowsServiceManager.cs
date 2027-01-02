using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace BILLIT.WhatsAppConnector.Services
{
    public static class WindowsServiceManager
    {
        public const string ServiceName = "BILLIT_DeviceAgent";
        public const string DisplayName = "BILLIT Device Agent";
        public const string Description = "Provides silent POS thermal receipt printing and optional WhatsApp messaging for BILLIT POS.";

        public static string Version { get; } =
            typeof(WindowsServiceManager).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        /// <summary>Runs a service command and returns the process exit code: 0 worked, anything else did not.</summary>
        public static async Task<int> HandleCommandAsync(string command)
        {
            if (command is "--help" or "-h")
            {
                PrintHelp();
                return 0;
            }

            if (!OperatingSystem.IsWindows())
            {
                Console.WriteLine("Error: Windows Service management commands are only supported on Windows.");
                return 1;
            }

            if (command == "--status") return await RunAsync("sc.exe", "query", ServiceName);

            if (!Environment.IsPrivilegedProcess)
            {
                Console.WriteLine("Error: run this command as administrator.");
                return 5;
            }

            try
            {
                switch (command)
                {
                    case "--install":
                        return await InstallServiceAsync(Environment.ProcessPath!);
                    case "--uninstall":
                        StopService();
                        await RemoveOldFirewallRuleAsync();
                        return IsInstalled() ? await RunAsync("sc.exe", "delete", ServiceName) : 0;
                    case "--start":
                        StartService();
                        return 0;
                    default: // --stop
                        StopService();
                        return 0;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.Message}{(ex.InnerException is { } inner ? " " + inner.Message : "")}");
                return 1;
            }
        }

        [SupportedOSPlatform("windows")]
        private static async Task<int> InstallServiceAsync(string exePath)
        {
            Console.WriteLine($"Installing '{DisplayName}' {Version} as a Windows Service...");

            StopService();

            // Before the first start, so settings and the WhatsApp login are never readable by other users.
            if (!await LockDownDataDirectoryAsync())
            {
                Console.WriteLine($"Error: could not secure {AppPaths.DataDirectory}.");
                return 1;
            }

            // An existing service is updated in place: deleting and recreating it fails while
            // another program (such as the Services window) still has it open.
            // The path is quoted so that Windows cannot mistake "C:\Program" for the program.
            var verb = IsInstalled() ? "config" : "create";
            var code = await RunAsync("sc.exe", verb, ServiceName,
                "binPath=", $"\"{exePath}\"", "start=", "auto", "obj=", "LocalSystem", "DisplayName=", DisplayName);
            if (code != 0) return code;

            await RunAsync("sc.exe", "description", ServiceName, Description);
            await RunAsync("sc.exe", "failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/10000/restart/20000");
            await RemoveOldFirewallRuleAsync();

            StartService();

            var port = ConnectorConfig.Load().Port;
            if (!await IsAnsweringAsync(port))
            {
                Console.WriteLine($"Error: the service started but does not answer on port {port}. Logs: {AppPaths.LogsDirectory}");
                return 1;
            }

            Console.WriteLine("\n✓ Installation complete. The agent starts automatically with Windows.");
            Console.WriteLine($"✓ Control panel: http://localhost:{port}/");
            return 0;
        }

        /// <summary>Leaves only SYSTEM and Administrators with access to the data folder and everything in it.</summary>
        private static async Task<bool> LockDownDataDirectoryAsync()
        {
            const string system = "*S-1-5-18", administrators = "*S-1-5-32-544"; // same on every Windows language
            var dir = AppPaths.DataDirectory;

            // Ownership first: whoever owns a file can always give themselves access again.
            // The reset then removes any permission somebody added by hand.
            return await RunAsync("icacls.exe", dir, "/setowner", administrators, "/T", "/Q") == 0
                && await RunAsync("icacls.exe", dir, "/reset", "/T", "/Q") == 0
                && await RunAsync("icacls.exe", dir, "/inheritance:r", "/grant:r",
                    $"{system}:(OI)(CI)F", $"{administrators}:(OI)(CI)F", "/Q") == 0;
        }

        /// <summary>
        /// Earlier versions opened port 5050 to the network. The agent only listens on this PC, and cloud
        /// jobs arrive over an outgoing connection, so no opening is needed.
        /// </summary>
        private static Task<int> RemoveOldFirewallRuleAsync() =>
            RunAsync("netsh.exe", "advfirewall", "firewall", "delete", "rule", $"name={DisplayName}");

        [SupportedOSPlatform("windows")]
        private static bool IsInstalled() =>
            ServiceController.GetServices().Any(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));

        [SupportedOSPlatform("windows")]
        private static void StopService()
        {
            if (!IsInstalled()) return;
            using var service = new ServiceController(ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped) return;
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
            Console.WriteLine("Service stopped.");
        }

        [SupportedOSPlatform("windows")]
        private static void StartService()
        {
            using var service = new ServiceController(ServiceName);
            if (service.Status == ServiceControllerStatus.Running) return;
            if (service.Status != ServiceControllerStatus.StartPending) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(45));
            Console.WriteLine("Service started.");
        }

        private static async Task<bool> IsAnsweringAsync(int port)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    using var response = await http.GetAsync($"http://localhost:{port}/api/health");
                    if (response.IsSuccessStatusCode) return true;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
                await Task.Delay(1000);
            }
            return false;
        }

        private static async Task<int> RunAsync(string fileName, params string[] arguments)
        {
            var psi = new ProcessStartInfo
            {
                // Full path, so a same-named program in the current folder is never run as administrator.
                FileName = Path.Combine(Environment.SystemDirectory, fileName),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            foreach (var text in new[] { await stdout, await stderr })
                if (!string.IsNullOrWhiteSpace(text)) Console.WriteLine(text.Trim());
            return process.ExitCode;
        }

        public static void PrintHelp()
        {
            Console.WriteLine("BILLIT Device Agent — Command Line Options:");
            Console.WriteLine("  (no args)      Run in normal host mode (as Windows Service or console dev host)");
            Console.WriteLine("  --install      Install as automatic Windows Service with restart recovery");
            Console.WriteLine("  --uninstall    Stop and delete the Windows Service");
            Console.WriteLine("  --start        Start the installed Windows Service");
            Console.WriteLine("  --stop         Stop the running Windows Service");
            Console.WriteLine("  --status       Check Windows Service status");
            Console.WriteLine("  --setup        Run interactive terminal configuration wizard");
            Console.WriteLine("  --help         Show this help information");
        }
    }
}
