using System.IO;
using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.MediaDash.Scanners;

internal static class MediaContentKinds
{
    internal static MediaContentKind ForPath(string path, BaseItemKind? itemKind = null)
    {
        var extension = Path.GetExtension(path);
        if (MediaFormats.Pictures.Contains(extension))
        {
            return MediaContentKind.Picture;
        }

        if (MediaFormats.Comics.Contains(extension))
        {
            return MediaContentKind.Comic;
        }

        if (MediaFormats.Books.Contains(extension))
        {
            return MediaContentKind.Book;
        }

        var audio = MediaFormats.Audio.Contains(extension);
        var video = MediaFormats.Video.Contains(extension);
        if (audio && !video)
        {
            return MediaContentKind.Audio;
        }

        if (video && !audio)
        {
            return itemKind switch
            {
                BaseItemKind.Photo => MediaContentKind.Picture,
                BaseItemKind.Audio or BaseItemKind.AudioBook => MediaContentKind.Audio,
                _ => MediaContentKind.Video
            };
        }

        return itemKind switch
        {
            BaseItemKind.Audio or BaseItemKind.AudioBook => MediaContentKind.Audio,
            BaseItemKind.Photo => MediaContentKind.Picture,
            BaseItemKind.Book => MediaContentKind.Book,
            _ => video ? MediaContentKind.Video : MediaContentKind.Unknown
        };
    }
}
