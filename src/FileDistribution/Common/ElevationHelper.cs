using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;

namespace FileDistribution.Common;

/// <summary>Administrator elevation detection and relaunch helpers.</summary>
public static class ElevationHelper
{
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Tries to start the current app elevated (triggers UAC). Returns true when the new process started.</summary>
    public static bool TryStartElevated()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return false;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            });

            return true;
        }
        catch
        {
            // The user cancelled the UAC prompt or the launch failed.
            return false;
        }
    }

    /// <summary>Relaunches the app as administrator: exits the current instance after the new process starts.</summary>
    public static bool RelaunchAsAdmin()
    {
        if (!TryStartElevated())
        {
            return false;
        }

        Application.Current?.Shutdown(0);
        return true;
    }
}
