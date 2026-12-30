namespace Trion.Plugins.Sdk.Components;

/// <summary>A file <see cref="ZipUpload"/> sent to the host: its upload id and the name it had. SDK 2.6.</summary>
public sealed record UploadedFile(string Id, string Name);
