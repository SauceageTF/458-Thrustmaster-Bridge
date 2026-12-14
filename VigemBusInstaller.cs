using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace WheelBridge;

/// <summary>
/// Runs the bundled ViGEmBus installer (redist\, the official signed 1.22.0
/// release), for when setup's own attempt was declined or the app runs from
/// source. Setup uses the same file, so it's shipped only once.
/// </summary>
public static class VigemBusInstaller
{
    public const string FileName = "ViGEmBus_1.22.0_x64_x86_arm64.exe";

    private const int ErrorCancelled = 1223;   // the user said no to UAC
    private const int RebootRequired = 3010;   // installed; Windows wants a restart to finish

    private static string InstallerPath => Path.Combine(AppContext.BaseDirectory, "redist", FileName);

    public static bool IsBundled => File.Exists(InstallerPath);

    public static async Task<DriverSetupResult> InstallAsync()
    {
        if (!IsBundled)
            return new(false, false, "The ViGEmBus installer isn't bundled with this copy. Download it from github.com/nefarius/ViGEmBus/releases.");

        int exitCode;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(InstallerPath, "/exenoui /qn /norestart")
            {
                UseShellExecute = true,
                Verb = "runas", // driver install: Windows asks for admin
            });
            if (process is null)
                return new(false, false, "Couldn't start the ViGEmBus installer.");
            await process.WaitForExitAsync();
            exitCode = process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new(false, true, "Install was cancelled at the Windows admin prompt.");
        }
        catch (Win32Exception ex)
        {
            return new(false, false, $"Couldn't start the ViGEmBus installer: {ex.Message}");
        }

        return exitCode switch
        {
            0 => new(true, false, "ViGEmBus installed. The virtual controller should connect in a moment."),
            RebootRequired => new(true, false, "ViGEmBus installed. If the virtual controller doesn't connect, restart Windows."),
            _ => new(false, false, $"ViGEmBus setup failed (error {exitCode})."),
        };
    }
}
