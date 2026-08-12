namespace MusicMcp.Validation;

public enum DiagnosticSeverity
{
    Warning,
    Error,
}

public sealed record Diagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Pointer,
    string Message,
    string? SuggestedFix = null);

public sealed record ValidationResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.All(Item => Item.Severity != DiagnosticSeverity.Error);
}
