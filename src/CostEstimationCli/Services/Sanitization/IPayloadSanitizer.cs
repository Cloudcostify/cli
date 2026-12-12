namespace CostEstimationCli.Services.Sanitization;

/// <summary>
/// The single sanitization step every outbound payload passes before it is sent to the estimation API.
/// </summary>
public interface IPayloadSanitizer
{
    /// <summary>
    /// Builds a new payload that holds only allowlisted, type-checked fields of a Pulumi preview or stack export.
    /// </summary>
    /// <exception cref="PayloadSanitizer.UnsupportedPayloadException">The payload is not a Pulumi preview or stack
    /// export, or a value looks like a secret. Nothing may be sent.</exception>
    string Sanitize(string json);
}
