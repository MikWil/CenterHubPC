using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CenterHubNew.MVVM.Services.TwitchDrops
{
    /// <summary>Turns the JSON our page scripts return into snapshots. Tolerant of null, missing fields and garbage.</summary>
    internal static class TwitchPageParser
    {
        private static readonly Regex LoginRx = new("^[a-z0-9_]{2,25}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Script for the directory page; returns {menu, login, cards:[{href,title}]}.</summary>
        public const string DirectoryScript = """
            (()=>{try{
              const cards=[...document.querySelectorAll('a[data-a-target="preview-card-image-link"]')].map(a=>{
                const art=a.closest('article');
                const h=art?(art.querySelector('h3')||art.querySelector('[data-a-target="preview-card-title-link"]')||art.querySelector('h4')):null;
                const img=a.querySelector('img');
                return {href:a.getAttribute('href')||'',title:h?(h.getAttribute('title')||h.textContent||''):(img?(img.getAttribute('alt')||''):'')};});
              return {menu:!!document.querySelector('[data-a-target="user-menu-toggle"]'),
                      login:!!document.querySelector('[data-a-target="login-button"]'),cards:cards};
            }catch(e){return null;}})()
            """;

        /// <summary>Script for a channel page; returns {path, video, paused, t, game}.</summary>
        public const string PlayerScript = """
            (()=>{try{
              const v=document.querySelector('video');const g=document.querySelector('[data-a-target="stream-game-link"]');
              return {path:location.pathname,video:!!v,paused:v?!!v.paused:true,t:v?(v.currentTime||0):0,
                      game:g?(g.getAttribute('href')||''):null};
            }catch(e){return null;}})()
            """;

        private static JsonElement? Root(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                // ExecuteScriptAsync may hand back a JSON string containing JSON; tolerate that.
                if (root.ValueKind == JsonValueKind.String)
                {
                    var inner = root.GetString();
                    if (string.IsNullOrWhiteSpace(inner)) return null;
                    using var doc2 = JsonDocument.Parse(inner);
                    return doc2.RootElement.ValueKind == JsonValueKind.Object ? doc2.RootElement.Clone() : null;
                }
                return root.ValueKind == JsonValueKind.Object ? root.Clone() : null;
            }
            catch (JsonException) { return null; }
        }

        private static bool Bool(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

        private static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        /// <summary>First path segment as a valid lower-case login, else null.</summary>
        internal static string? LoginFromPath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var seg = path.Trim('/').Split('/', 2)[0];
            var q = seg.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) seg = seg[..q];
            return LoginRx.IsMatch(seg) ? seg.ToLowerInvariant() : null;
        }

        public static DirectorySnapshot ParseDirectory(string? json)
        {
            var root = Root(json);
            if (root is null) return new DirectorySnapshot(false, null, Array.Empty<TwitchChannel>());
            var o = root.Value;

            bool menu = Bool(o, "menu"), login = Bool(o, "login");
            bool? signedIn = menu ? !login : null;

            var list = new List<TwitchChannel>();
            var seen = new HashSet<string>();
            if (o.TryGetProperty("cards", out var cards) && cards.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cards.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    var name = LoginFromPath(Str(c, "href"));
                    if (name is null || !seen.Add(name)) continue;
                    var title = Str(c, "title")?.Trim();
                    list.Add(new TwitchChannel(name, string.IsNullOrEmpty(title) ? null : title));
                }
            }
            return new DirectorySnapshot(menu, signedIn, list);
        }

        public static PlayerSnapshot ParsePlayer(string? json)
        {
            var root = Root(json);
            if (root is null) return new PlayerSnapshot(null, false, true, 0, null);
            var o = root.Value;

            var channel = LoginFromPath(Str(o, "path"));
            double t = 0;
            if (o.TryGetProperty("t", out var tp) && tp.ValueKind == JsonValueKind.Number && tp.TryGetDouble(out var d)
                && !double.IsNaN(d) && !double.IsInfinity(d) && d > 0)
                t = d;
            bool paused = !o.TryGetProperty("paused", out var pp) || pp.ValueKind != JsonValueKind.False;

            string? slug = null;
            var href = Str(o, "game");
            if (!string.IsNullOrEmpty(href))
            {
                const string marker = "/directory/category/";
                var i = href.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (i >= 0)
                {
                    var rest = href[(i + marker.Length)..];
                    var end = rest.IndexOfAny(new[] { '/', '?', '#' });
                    if (end >= 0) rest = rest[..end];
                    if (rest.Length > 0) slug = rest.ToLowerInvariant();
                }
            }
            return new PlayerSnapshot(channel, Bool(o, "video"), paused, t, slug);
        }
    }
}
