namespace Jellyfin.Plugin.MediaDash.Scanners;

/// <summary>Content rules for supported files, independent of Jellyfin's library classification.</summary>
internal enum MediaContentKind
{
    Unknown,
    Video,
    Audio,
    Picture,
    Book,
    Comic
}
