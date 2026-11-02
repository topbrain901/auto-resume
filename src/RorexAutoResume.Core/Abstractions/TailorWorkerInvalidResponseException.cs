namespace RorexAutoResume.Core.Abstractions;

/// <summary>
/// Signals that a worker received a stable, completed response that cannot be
/// accepted as a resume. Repeating the same job without changing its input or
/// prompt is not expected to repair the response.
/// </summary>
public sealed class TailorWorkerInvalidResponseException : InvalidOperationException
{
    public TailorWorkerInvalidResponseException(string message, string? parserError = null)
        : base(message)
    {
        ParserError = parserError;
    }

    public string? ParserError { get; }
}
