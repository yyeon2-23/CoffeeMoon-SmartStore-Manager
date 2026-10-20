using CoffeeMoon.StoreSync.Infrastructure.Http;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CoffeeMoon.StoreSync.Infrastructure.Logging;

/// <summary>
/// Configures rolling file logging.
///
/// A redaction enricher is attached at the sink level rather than relying on every call site to
/// remember: a credential that reaches a log file has already leaked, so the last line of defence
/// belongs where all messages converge.
/// </summary>
public static class LoggingSetup
{
    /// <summary>Creates a logger factory writing daily rolling files under the log directory.</summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="retainedDays">Days of log files to keep.</param>
    /// <param name="verbose">When true, debug messages are written as well.</param>
    public static ILoggerFactory CreateLoggerFactory(AppPaths paths, int retainedDays, bool verbose = false)
    {
        ArgumentNullException.ThrowIfNull(paths);

        paths.EnsureDirectories();

        int retained = Math.Clamp(retainedDays, 1, 365);

        Logger serilog = new LoggerConfiguration()
            .MinimumLevel.Is(verbose ? LogEventLevel.Debug : LogEventLevel.Information)
            // Microsoft.Extensions.Http logs four Information entries for every request. At a
            // 60-second poll that buries the operator-facing Korean messages this log exists for,
            // so the HTTP plumbing is raised to Warning while the clients keep logging outcomes
            // themselves. Raised to Debug in verbose mode when request tracing is actually wanted.
            .MinimumLevel.Override(
                "System.Net.Http.HttpClient",
                verbose ? LogEventLevel.Debug : LogEventLevel.Warning)
            .Enrich.With<RedactingEnricher>()
            .WriteTo.File(
                path: paths.LogFilePattern,
                // Timestamps and numbers in log files stay culture invariant so a log written on a
                // Korean-locale machine is still machine-readable.
                formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,
                retainedFileTimeLimit: TimeSpan.FromDays(retained),
                retainedFileCountLimit: retained + 2,
                fileSizeLimitBytes: 16L * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: false,
                encoding: System.Text.Encoding.UTF8,
                outputTemplate:
                    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}{NewLine}    {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        return LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(serilog, dispose: true);
        });
    }
}

/// <summary>
/// Rewrites every rendered message property through <see cref="SecretRedactor"/>.
/// </summary>
internal sealed class RedactingEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(propertyFactory);

        // Only scalar string properties can carry a credential in practice; rewriting those
        // covers response bodies, URLs and error messages.
        List<KeyValuePair<string, LogEventPropertyValue>>? replacements = null;

        foreach (KeyValuePair<string, LogEventPropertyValue> property in logEvent.Properties)
        {
            if (property.Value is not ScalarValue { Value: string text })
            {
                continue;
            }

            string redacted = SecretRedactor.Redact(text);
            if (string.Equals(redacted, text, StringComparison.Ordinal))
            {
                continue;
            }

            replacements ??= [];
            replacements.Add(new KeyValuePair<string, LogEventPropertyValue>(
                property.Key, new ScalarValue(redacted)));
        }

        if (replacements is null)
        {
            return;
        }

        foreach (KeyValuePair<string, LogEventPropertyValue> replacement in replacements)
        {
            logEvent.AddOrUpdateProperty(new LogEventProperty(replacement.Key, replacement.Value));
        }
    }
}
