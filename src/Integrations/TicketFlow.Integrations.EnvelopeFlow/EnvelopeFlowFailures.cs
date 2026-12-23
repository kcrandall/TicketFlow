namespace TicketFlow.Integrations.EnvelopeFlow;

internal static class EnvelopeFlowFailures
{
    /// <summary>
    /// EnvelopeFlow's chat and WhatsApp transports name the only refusal worth repeating by this code, as EnvelopeFlow's own delivery
    /// bridge reads it. A delay alone decides nothing: providers may omit it from a rate limit, or add it to a final refusal.
    /// </summary>
    public static bool IsRateLimit(string? code) => string.Equals(code, "rate_limited", StringComparison.Ordinal);
}
