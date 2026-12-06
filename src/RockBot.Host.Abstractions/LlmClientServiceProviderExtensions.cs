namespace RockBot.Host;

/// <summary>
/// For code that uses the model only when one is configured.
/// </summary>
public static class LlmClientServiceProviderExtensions
{
    /// <summary>
    /// The <see cref="ILlmClient"/>, or null when the host has no model. A full host registers
    /// <see cref="ILlmClient"/> whether or not a <see cref="TieredChatClientRegistry"/> exists, so
    /// a plain <c>GetService&lt;ILlmClient&gt;()</c> on a host with no registry throws instead of
    /// returning null. This checks for the registry first.
    /// </summary>
    public static ILlmClient? GetLlmClientIfConfigured(this IServiceProvider services) =>
        services.GetService(typeof(TieredChatClientRegistry)) is null
            ? null
            : services.GetService(typeof(ILlmClient)) as ILlmClient;
}
