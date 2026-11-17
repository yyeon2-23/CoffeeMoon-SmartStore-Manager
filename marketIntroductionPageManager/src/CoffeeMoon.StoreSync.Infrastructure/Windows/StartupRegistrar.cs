using System.Diagnostics;
using System.Runtime.Versioning;
using CoffeeMoon.StoreSync.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace CoffeeMoon.StoreSync.Infrastructure.Windows;

/// <summary>
/// Manages the per-user Run entry that starts the application after the operator signs in.
///
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run is deliberate: it needs no administrator
/// rights and it runs only for this Windows account. It also means the application starts *after*
/// sign-in, never before it, which is the honest limit of this approach.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupRegistrar : IStartupRegistrar
{
    /// <summary>Registry key holding per-user startup entries.</summary>
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Value name used for this application.</summary>
    public const string ValueName = "CoffeeMoonStoreSync";

    /// <summary>Command-line switch that tells the application it was started by Windows.</summary>
    public const string StartupSwitch = "--startup";

    private readonly ILogger<StartupRegistrar> _logger;
    private readonly string _executablePath;

    /// <summary>Initializes the registrar for the running executable.</summary>
    public StartupRegistrar(ILogger<StartupRegistrar> logger)
        : this(logger, ResolveExecutablePath())
    {
    }

    /// <summary>Initializes the registrar for an explicit executable path. Used by tests.</summary>
    public StartupRegistrar(ILogger<StartupRegistrar> logger, string executablePath)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _executablePath = executablePath ?? throw new ArgumentNullException(nameof(executablePath));
    }

    /// <summary>The exact command line that would be written to the registry.</summary>
    public string ExpectedCommand => BuildCommand(_executablePath);

    /// <inheritdoc />
    public bool IsRegistered()
    {
        string? existing = GetRegisteredCommand();
        if (existing is null)
        {
            return false;
        }

        // Compare the resolved executable path rather than the whole string, so a manually
        // edited entry that still points here is treated as registered.
        string? existingPath = ExtractExecutablePath(existing);
        return existingPath is not null
            && string.Equals(
                Path.GetFullPath(existingPath),
                Path.GetFullPath(_executablePath),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public string? GetRegisteredCommand()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) as string;
    }

    /// <inheritdoc />
    public void Register()
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException($"레지스트리 키를 열 수 없습니다: HKCU\\{RunKeyPath}");

        string command = ExpectedCommand;
        key.SetValue(ValueName, command, RegistryValueKind.String);

        _logger.LogInformation("Windows 시작 시 자동 실행을 등록했습니다. ({Command})", command);
    }

    /// <inheritdoc />
    public void Unregister()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(ValueName) is null)
        {
            return;
        }

        key.DeleteValue(ValueName, throwOnMissingValue: false);
        _logger.LogInformation("Windows 시작 시 자동 실행 등록을 해제했습니다.");
    }

    /// <summary>
    /// Builds the registry command. The executable path is always quoted, because an installation
    /// under a path containing spaces (the default under Program Files) would otherwise be parsed
    /// as several arguments and fail to launch.
    /// </summary>
    public static string BuildCommand(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        return $"\"{executablePath}\" {StartupSwitch}";
    }

    /// <summary>Extracts the executable path from a registry command value.</summary>
    public static string? ExtractExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        string trimmed = command.Trim();

        if (trimmed.StartsWith('"'))
        {
            int closing = trimmed.IndexOf('"', 1);
            return closing > 1 ? trimmed[1..closing] : null;
        }

        int space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? trimmed : trimmed[..space];
    }

    /// <summary>
    /// Resolves the path of the running executable. For a self-contained published application
    /// this is the .exe; the process path is used rather than the assembly location because the
    /// assembly may be inside a bundle.
    /// </summary>
    public static string ResolveExecutablePath()
    {
        string? path = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            return path;
        }

        using Process current = Process.GetCurrentProcess();
        string? moduleName = current.MainModule?.FileName;

        return !string.IsNullOrWhiteSpace(moduleName)
            ? moduleName
            : throw new InvalidOperationException("실행 파일 경로를 확인할 수 없습니다.");
    }
}
