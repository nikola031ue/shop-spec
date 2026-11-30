using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Shop.Api.Observability;

/// <summary>
/// One line per log entry, with the request's trace id when it is traced (spec 006 FR-024):
/// <c>info: Category[0] message trace=id</c>. Line breaks are escaped, so no text can pose as an entry.
/// </summary>
public sealed class LineConsoleFormatter() : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "line";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var level = logEntry.LogLevel switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit",
        };
        var text = logEntry.Formatter(logEntry.State, logEntry.Exception);
        if (logEntry.Exception is { } e)
        {
            text += " " + e;
        }

        var trace = Activity.Current is { Recorded: true } activity ? " trace=" + activity.TraceId : "";
        textWriter.WriteLine($"{level}: {logEntry.Category}[{logEntry.EventId.Id}] {OneLine(text)}{trace}");
    }

    private static string OneLine(string text) =>
        text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}

public static class LineConsole
{
    public static ILoggingBuilder AddLineConsole(this ILoggingBuilder logging) => logging
        .AddConsoleFormatter<LineConsoleFormatter, ConsoleFormatterOptions>()
        .AddConsole(o => o.FormatterName = LineConsoleFormatter.FormatterName);
}
