using System.Security;
using Microsoft.Win32;

namespace Sheath.Platform.Windows;

internal static class WindowsElevationHelper
{
    internal const string SudoRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo";
    internal const string SudoEnabledValueName = "Enabled";

    public static bool IsElevated() => Environment.IsPrivilegedProcess;

    public static bool IsNativeSudoEnabled() =>
        IsNativeSudoEnabled(
            static () => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100),
            ReadSudoEnabledRegistryValue
        );

    internal static bool IsNativeSudoEnabled(
        Func<bool> isWin11_24H2OrLater,
        Func<object?> readSudoEnabledValue
    )
    {
        if (!isWin11_24H2OrLater())
        {
            return false;
        }

        try
        {
            return readSudoEnabledValue() is int v && v != 0;
        }
        catch (Exception ex) when (
            ex is SecurityException
                or UnauthorizedAccessException
                or IOException
                or PlatformNotSupportedException
        )
        {
            return false;
        }
    }

    public static string BuildElevationHint(string command) =>
        BuildElevationHint(command, IsNativeSudoEnabled());

    internal static string BuildElevationHint(string command, bool nativeSudoEnabled) =>
        nativeSudoEnabled
            ? $"Run 'sudo {command}' or run '{command}' from an elevated terminal (Run as Administrator)."
            : $"Run '{command}' from an elevated terminal (Run as Administrator).";

    public static string BuildGeneralElevationHint() =>
        BuildGeneralElevationHint(IsNativeSudoEnabled());

    internal static string BuildGeneralElevationHint(bool nativeSudoEnabled) =>
        nativeSudoEnabled
            ? "Run this command with 'sudo' or from an elevated terminal (Run as Administrator)."
            : "Run this command from an elevated terminal (Run as Administrator).";

    private static object? ReadSudoEnabledRegistryValue()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(SudoRegistryKeyPath, writable: false);
        return key?.GetValue(SudoEnabledValueName);
    }
}
