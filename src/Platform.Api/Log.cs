using Platform.Data;

namespace Platform.Api;

// Every line of this project that [LoggerMessage] writes stands in this one declaration, and nowhere else. The generator of
// .NET 10.0 writes the declarations that hold them in another order at each build, and then two builds give other bytes.
static partial class Log
{
    [LoggerMessage(LogLevel.Error, "not ready")]
    internal static partial void NotReady(ILogger log, Exception problem);

    [LoggerMessage(LogLevel.Error, "the newest runs could not be read")]
    internal static partial void NotRead(ILogger log, Exception? problem);

    [LoggerMessage("{Feed} {Event}: {Stored}")]
    internal static partial void Took(ILogger log, LogLevel level, string feed, string @event, Stored stored);

    [LoggerMessage(LogLevel.Error, "{Feed} {Event}: not stored")]
    internal static partial void NotStored(ILogger log, string feed, string @event, Exception problem);

    [LoggerMessage(LogLevel.Warning, "{Feed}: refused {Number} since the last line like this, {Reason}")]
    internal static partial void Refused(ILogger log, string feed, long number, string reason);
}
