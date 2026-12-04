using Microsoft.Extensions.Logging;

namespace BrightTime.Migrate;

internal static partial class MigrateLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Taking the migration lock; another run holding it is waited for.")]
    public static partial void Locking(ILogger logger);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Applying {Name}.")]
    public static partial void Applying(ILogger logger, string name);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Applied {Name} in {Milliseconds} ms.")]
    public static partial void Applied(ILogger logger, string name, long milliseconds);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Up to date: all {Count} migrations have run.")]
    public static partial void UpToDate(ILogger logger, int count);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "Refused: {Reason}")]
    public static partial void Refused(ILogger logger, string reason);

    [LoggerMessage(EventId = 6, Level = LogLevel.Error,
        Message = "{Name} failed at line {Line}: {SqlState} {Text} {Detail} {Where}")]
    public static partial void Failed(ILogger logger, string name, int? line, string sqlState, string text, string? detail, string? where);
}
