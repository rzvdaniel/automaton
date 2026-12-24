using System.Net;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Automaton.Core.Logs;

public static class MaskedSinkExtensions
{
    /// <summary>Every sink added in <paramref name="configure"/> receives events with personal data hidden (<see cref="PersonalData"/>).</summary>
    public static LoggerConfiguration Masked(this LoggerSinkConfiguration sinks, Action<LoggerSinkConfiguration> configure)
        => sinks.Sink(LoggerSinkConfiguration.Wrap(inner => new MaskedSink(inner), configure));
}

internal sealed class MaskedSink(ILogEventSink inner) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var template = PersonalData.Mask(logEvent.MessageTemplate.Text);
        inner.Emit(new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            Mask(logEvent.Exception),
            template == logEvent.MessageTemplate.Text ? logEvent.MessageTemplate : new MessageTemplateParser().Parse(template),
            logEvent.Properties.Select(property => new LogEventProperty(property.Key, Mask(property.Value))),
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default));
    }

    private static Exception? Mask(Exception? exception)
    {
        if (exception is null) return null;
        var text = exception.ToString();
        var masked = PersonalData.Mask(text);
        return masked == text ? exception : new MaskedException(exception, masked);
    }

    private static LogEventPropertyValue Mask(LogEventPropertyValue value) => value switch
    {
        ScalarValue { Value: string text } => new ScalarValue(PersonalData.Mask(text)),
        ScalarValue { Value: IPAddress or IPEndPoint or Uri } scalar => new ScalarValue(PersonalData.Mask(scalar.Value.ToString()!)),
        SequenceValue sequence => new SequenceValue(sequence.Elements.Select(Mask)),
        StructureValue structure => new StructureValue(
            structure.Properties.Select(property => new LogEventProperty(property.Name, Mask(property.Value))), structure.TypeTag),
        DictionaryValue dictionary => new DictionaryValue(
            dictionary.Elements.Select(element => KeyValuePair.Create((ScalarValue)Mask(element.Key), Mask(element.Value)))
                .DistinctBy(element => element.Key)),
        _ => value
    };

    private sealed class MaskedException(Exception original, string text) : Exception(PersonalData.Mask(original.Message))
    {
        public override string? StackTrace => original.StackTrace;
        public override string ToString() => text;
    }
}
