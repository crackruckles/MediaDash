using System;
using System.IO;

namespace Jellyfin.Plugin.MediaDash.Fixers;

/// <summary>Do not retry, purge, or claim that a source is unchanged when this exception is raised.</summary>
internal sealed class RecycleRenameNeedsReviewException(Exception? cause = null)
    : IOException("A recycle or restore operation needs manual review. MediaDash did not retry it or discard its recovery information. Check the original path and recycle batch before making further changes.", cause);
