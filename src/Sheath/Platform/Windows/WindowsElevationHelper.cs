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
        ArgumentNullException.ThrowIfNull(isWin11_24H2OrLater);
        ArgumentNullException.ThrowIfNull(readSudoEnabledValue);

        if (!isWin11_24H2OrLater())
        {
            return false;
        }

        try
        {
            return IsNonZeroDwordValue(readSudoEnabledValue());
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

    internal static string BuildElevationHint(string command, bool nativeSudoEnabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        return nativeSudoEnabled
            ? $"Run 'sudo {command}' or run '{command}' from an elevated terminal (Run as Administrator)."
            : $"Run '{command}' from an elevated terminal (Run as Administrator).";
    }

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

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(SudoRegistryKeyPath, writable: false);
            return key?.GetValue(SudoEnabledValueName);
        }
        catch (Exception ex) when (
            ex is SecurityException
                or UnauthorizedAccessException
                or IOException
                or PlatformNotSupportedException
        )
        {
            return null;
        }
    }

    private static bool IsNonZeroDwordValue(object? rawValue) =>
        rawValue switch
        {
            int intValue => intValue != 0,
            uint uintValue => uintValue != 0,
            long longValue => longValue != 0,
            ulong ulongValue => ulongValue != 0,
            byte byteValue => byteValue != 0,
            string strValue when int.TryParse(strValue, out int parsed) => parsed != 0,
            _ => false,
        };
}
