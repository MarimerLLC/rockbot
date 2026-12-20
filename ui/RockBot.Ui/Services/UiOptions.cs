namespace RockBot.Ui.Services;

/// <summary>The UI's own settings, bound from the <c>Ui</c> configuration section (besides the
/// <c>Host</c> section's).</summary>
public sealed class UiOptions
{
    /// <summary>
    /// The most bytes one attached file may have (<c>Ui:MaxUploadBytes</c>): a file over it shows
    /// an error chip and isn't uploaded. The default matches the Host's own cap —
    /// <c>HostOptions.MaxUploadBytes</c> in src/RockBot.Host/HostOptions.cs — so the page refuses
    /// what the Host would refuse anyway (a 413), and lets through what the Host takes.
    /// Blazor's <c>IBrowserFile.OpenReadStream</c> defaults to 512 KB and throws past it, so the
    /// cap has to be passed explicitly.
    /// </summary>
    public long MaxUploadBytes { get; set; } = 52_428_800; // 50 MiB, the Host's default
}