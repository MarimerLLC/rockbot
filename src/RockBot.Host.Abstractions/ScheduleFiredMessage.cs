using System.Text.Json.Serialization;
using RockBot.UserProxy;

namespace RockBot.Host;

/// <summary>
/// Message dispatched through the agent pipeline when a schedule fires.
/// </summary>
/// <param name="ScheduleName">Name of the schedule that fired.</param>
/// <param name="Description">The schedule's description: the agent's instructions for this run.</param>
/// <param name="IsSystem">When true the schedule is a system-internal background job.</param>
/// <param name="ClientCapabilities">
/// Rendering capabilities authored at schedule time. Propagated from
/// <see cref="Schedule.ClientCapabilities"/> so the handler does not need to
/// re-fetch from the store on every fire.
/// </param>
/// <remarks>
/// The JSON names are those of the message before #922 (<c>taskName</c>, <c>isSystemTask</c>), so a
/// fire published by the previous release under <see cref="LegacyMessageType"/> still deserializes.
/// </remarks>
public sealed record ScheduleFiredMessage(
    [property: JsonPropertyName("taskName")] string ScheduleName,
    string Description,
    [property: JsonPropertyName("isSystemTask")] bool IsSystem = false,
    ClientCapabilities ClientCapabilities = ClientCapabilities.None)
{
    /// <summary>
    /// The bus type name this message had before #922 (<c>ScheduledTaskMessage</c>). The agent also
    /// accepts it for one release, so a fire in flight across the upgrade is still handled.
    /// </summary>
    public const string LegacyMessageType = "RockBot.Host.ScheduledTaskMessage";
}
