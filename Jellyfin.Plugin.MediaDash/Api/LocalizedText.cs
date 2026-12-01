using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.MediaDash.Api;

/// <summary>
/// A message the dashboard shows in the user's language: a key into the page's string table plus
/// the values for its {0}, {1}… placeholders. Sent next to the English text, which the page falls
/// back to when it has no translation for the key.
/// </summary>
public sealed class LocalizedText
{
    /// <summary>Initializes a new instance of the <see cref="LocalizedText"/> class.</summary>
    /// <param name="key">String-table key.</param>
    /// <param name="args">Placeholder values.</param>
    public LocalizedText(string key, params object[] args)
    {
        Key = key;
        Args = (args ?? []).Select(a => Convert.ToString(a, CultureInfo.InvariantCulture) ?? string.Empty).ToArray();
    }

    /// <summary>Gets the string-table key.</summary>
    public string Key { get; }

    /// <summary>Gets the placeholder values, already formatted.</summary>
    public IReadOnlyList<string> Args { get; }
}
