using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamCmdHelper;

/// <summary>One public comment on a Workshop item.</summary>
/// <param name="AuthorId">The commenter's Steam account id (the short one Steam's pages use).</param>
public sealed record WorkshopComment(string ItemId, string Id, string Author, long AuthorId, DateTime Posted, string Text)
{
    /// <summary>Words that usually mean a player hit a problem with the mod.</summary>
    static readonly Regex Trouble = new(@"\b(errors?|exceptions?|red (text|errors?)|crash\w*|bugs?|bugged|broken|break[s]?|doesn'?t work|not working|won'?t (load|work)|"
        + @"conflicts?|incompatib\w*|nullreference|null ?ref\w*|NRE|desync\w*|stack ?trace|log\b|freez\w*|lag\w*|tps|issue[s]?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public bool Flagged => Trouble.IsMatch(Text);
}

/// <summary>
/// The comment inbox: the text of the public comments on your Workshop items, read from Steam Community's own comment
/// pages (Steam's API only gives the count), with the ones that sound like a bug report flagged and a handled mark that
/// is kept between runs. Your own replies are left out.
/// </summary>
public static class WorkshopComments
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Steam ids of the form 7656119xxxxxxxxxx are this much more than the account id.</summary>
    const long SteamId64Base = 76561197960265728L;

    public static string DefaultFile => Path.Combine(AppSettings.Folder, "comment-inbox.json");

    /// <summary>The item owner's 64-bit Steam id, read from the item's page; null when the page has none (a hidden or removed item).</summary>
    public static async Task<string?> OwnerAsync(string itemId, CancellationToken ct)
    {
        var html = await Http.GetStringAsync($"https://steamcommunity.com/sharedfiles/filedetails/?id={Uri.EscapeDataString(itemId)}", ct);
        return OwnerIn(html, itemId);
    }

    public static string? OwnerIn(string html, string itemId) =>
        Regex.Match(html, @"commentthread_PublishedFile_Public_(\d{17})_" + Regex.Escape(itemId)) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The newest <paramref name="count"/> comments on the item, by others than its owner.</summary>
    public static async Task<List<WorkshopComment>> FetchAsync(string itemId, string owner, int count, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent(new Dictionary<string, string> { ["start"] = "0", ["count"] = count.ToString(), ["feature2"] = "-1" });
        using var resp = await Http.PostAsync($"https://steamcommunity.com/comment/PublishedFile_Public/render/{owner}/{Uri.EscapeDataString(itemId)}/", body, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("comments_html", out var html) || html.GetString() is not { } text) return new();
        var ownerAccount = long.TryParse(owner, out var o) ? o - SteamId64Base : -1;
        return Parse(itemId, text).Where(c => c.AuthorId != ownerAccount).ToList();
    }

    static readonly Regex Block = new(@"<div[^>]*class=""commentthread_comment[ ""][^>]*id=""comment_(?<id>\d+)""(?<body>.*?)<div class=""comment_footer_ctn""",
        RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex Author = new(@"class=""[^""]*commentthread_author_link""[^>]*data-miniprofile=""(?<acc>\d+)""[^>]*>\s*<bdi>(?<name>.*?)</bdi>", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex Stamp = new(@"data-timestamp=""(?<t>\d+)""", RegexOptions.Compiled);
    static readonly Regex Body = new(@"<div class=""commentthread_comment_text""[^>]*>(?<text>.*?)</div>", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>Reads the comments out of Steam's comment-thread HTML.</summary>
    public static List<WorkshopComment> Parse(string itemId, string html)
    {
        var list = new List<WorkshopComment>();
        foreach (Match m in Block.Matches(html))
        {
            var block = m.Groups["body"].Value;
            var a = Author.Match(block);
            var t = Stamp.Match(block);
            var b = Body.Match(block);
            if (!b.Success) continue;
            list.Add(new WorkshopComment(itemId, m.Groups["id"].Value,
                a.Success ? Plain(a.Groups["name"].Value) : "",
                a.Success && long.TryParse(a.Groups["acc"].Value, out var acc) ? acc : 0,
                t.Success && long.TryParse(t.Groups["t"].Value, out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime : DateTime.MinValue,
                Plain(b.Groups["text"].Value)));
        }
        return list;
    }

    /// <summary>HTML to plain text: line breaks kept, tags dropped (a quote's or a link's text stays), entities decoded.</summary>
    public static string Plain(string html)
    {
        var s = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        return string.Join("\n", s.Split('\n').Select(l => l.Trim())).Trim();
    }

    // ------------------------------------------------------------ handled marks

    sealed class Store
    {
        public HashSet<string> Handled { get; set; } = new();
    }

    static readonly object Gate = new();

    public static HashSet<string> Handled(string? path = null)
    {
        lock (Gate)
        {
            try
            {
                var p = path ?? DefaultFile;
                if (File.Exists(p)) return JsonSerializer.Deserialize<Store>(File.ReadAllText(p))?.Handled ?? new();
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
            return new();
        }
    }

    /// <summary>Marks comments handled (or not), by comment id.</summary>
    public static void SetHandled(IEnumerable<string> ids, bool handled, string? path = null)
    {
        lock (Gate)
        {
            var set = Handled(path);
            foreach (var id in ids) { if (handled) set.Add(id); else set.Remove(id); }
            var p = path ?? DefaultFile;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, JsonSerializer.Serialize(new Store { Handled = set }));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string Link(WorkshopComment c) => $"https://steamcommunity.com/sharedfiles/filedetails/comments/{c.ItemId}";
}
