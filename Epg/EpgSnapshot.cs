using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml.Linq;

namespace Jellyfin.Plugin.BulsatcomChannel.Epg
{
    /// <summary>
    /// In-memory view of the generated XMLTV (re-parsed only when the file changes), used by the plugin's
    /// web page to answer "what is on now / next" and "what is the schedule of this channel" at request time.
    /// </summary>
    public static class EpgSnapshot
    {
        public sealed class Slot
        {
            public DateTimeOffset Start { get; set; }
            public DateTimeOffset Stop { get; set; }
            public string Title { get; set; } = string.Empty;
            public string? Description { get; set; }
            public string? Poster { get; set; }
            public string? Category { get; set; }
        }

        public sealed class ChannelMeta
        {
            public string Id { get; set; } = string.Empty;
            public string? Number { get; set; }
            public string Title { get; set; } = string.Empty;
            public string? Genre { get; set; }
            public string? Logo { get; set; }
        }

        private static readonly object Gate = new object();
        private static string? _path;
        private static DateTime _mtime;
        private static Dictionary<string, List<Slot>> _slots = new Dictionary<string, List<Slot>>(StringComparer.OrdinalIgnoreCase);
        private static List<ChannelMeta> _channels = new List<ChannelMeta>();

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>Turns the loopback URLs the plugin writes into the XML into paths a browser can resolve against the server.</summary>
        public static string? Relative(string? url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return url;
            }

            var i = url.IndexOf("/Plugins/Bulsatcom/", StringComparison.Ordinal);
            if (i >= 0 && (url.StartsWith("http://127.0.0.1", StringComparison.Ordinal) || url.StartsWith("http://localhost", StringComparison.Ordinal)))
            {
                return url.Substring(i + 1);
            }

            return url;
        }

        private static bool Load(Plugin plugin)
        {
            var dir = plugin.DataFolderPath;
            var xmlPath = Path.Combine(dir, plugin.Configuration.EpgFileName);
            if (!File.Exists(xmlPath))
            {
                return false;
            }

            var mtime = File.GetLastWriteTimeUtc(xmlPath);
            lock (Gate)
            {
                if (_path == xmlPath && _mtime == mtime && _channels.Count > 0)
                {
                    return true;
                }

                var doc = XDocument.Load(xmlPath);
                var slots = new Dictionary<string, List<Slot>>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in doc.Root?.Elements("programme") ?? Enumerable.Empty<XElement>())
                {
                    if (!EpgEnricher.TryParseXmltvTime((string?)p.Attribute("start"), out var a) ||
                        !EpgEnricher.TryParseXmltvTime((string?)p.Attribute("stop"), out var b))
                    {
                        continue;
                    }

                    var ch = (string?)p.Attribute("channel") ?? string.Empty;
                    if (!slots.TryGetValue(ch, out var list))
                    {
                        slots[ch] = list = new List<Slot>();
                    }

                    list.Add(new Slot
                    {
                        Start = a,
                        Stop = b,
                        Title = p.Element("title")?.Value ?? string.Empty,
                        Description = p.Element("desc")?.Value,
                        Poster = Relative(p.Element("icon")?.Attribute("src")?.Value),
                        Category = p.Elements("category").Select(c => c.Value).FirstOrDefault()
                    });
                }

                foreach (var l in slots.Values)
                {
                    l.Sort((x, y) => x.Start.CompareTo(y.Start));
                }

                var channels = new List<ChannelMeta>();
                var metaPath = Path.Combine(dir, "nownext.json");
                if (File.Exists(metaPath))
                {
                    try
                    {
                        using var j = JsonDocument.Parse(File.ReadAllText(metaPath));
                        foreach (var c in j.RootElement.GetProperty("channels").EnumerateArray())
                        {
                            channels.Add(new ChannelMeta
                            {
                                Id = c.GetProperty("id").GetString() ?? string.Empty,
                                Number = c.TryGetProperty("number", out var n) ? n.GetString() : null,
                                Title = c.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                                Genre = c.TryGetProperty("genre", out var g) ? g.GetString() : null,
                                Logo = Relative(c.TryGetProperty("logo", out var lg) ? lg.GetString() : null)
                            });
                        }
                    }
                    catch
                    {
                        channels.Clear();
                    }
                }

                if (channels.Count == 0)
                {
                    foreach (var c in doc.Root?.Elements("channel") ?? Enumerable.Empty<XElement>())
                    {
                        channels.Add(new ChannelMeta
                        {
                            Id = (string?)c.Attribute("id") ?? string.Empty,
                            Title = c.Element("display-name")?.Value ?? string.Empty,
                            Logo = Relative(c.Element("icon")?.Attribute("src")?.Value)
                        });
                    }
                }

                _slots = slots;
                _channels = channels;
                _path = xmlPath;
                _mtime = mtime;
                return true;
            }
        }

        private static object? Describe(Slot? s)
        {
            return s == null ? null : new
            {
                title = s.Title,
                description = s.Description,
                start = s.Start.ToString("o", CultureInfo.InvariantCulture),
                stop = s.Stop.ToString("o", CultureInfo.InvariantCulture),
                poster = s.Poster,
                category = s.Category
            };
        }

        /// <summary>Now/next for every channel, computed at the moment of the request.</summary>
        public static string? NowNextJson(Plugin plugin)
        {
            if (!Load(plugin))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            List<ChannelMeta> channels;
            Dictionary<string, List<Slot>> slots;
            lock (Gate)
            {
                channels = _channels;
                slots = _slots;
            }

            var result = channels.Select(c =>
            {
                slots.TryGetValue(c.Id, out var list);
                var current = list?.FirstOrDefault(s => s.Start <= now && now < s.Stop);
                var next = list?.Where(s => s.Start >= (current?.Stop ?? now)).OrderBy(s => s.Start).FirstOrDefault();
                return new { id = c.Id, number = c.Number, title = c.Title, genre = c.Genre, logo = c.Logo, now = Describe(current), next = Describe(next) };
            }).ToList();

            return JsonSerializer.Serialize(new { generated = now.ToString("o", CultureInfo.InvariantCulture), channels = result }, Json);
        }

        /// <summary>The schedule of one channel from a little before now until <paramref name="hours"/> ahead.</summary>
        public static string? ScheduleJson(Plugin plugin, string channelId, int hours)
        {
            if (!Load(plugin))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var until = now.AddHours(Math.Clamp(hours, 1, 72));
            List<Slot> list;
            lock (Gate)
            {
                list = _slots.TryGetValue(channelId, out var l) ? l : new List<Slot>();
            }

            var items = list.Where(s => s.Stop > now.AddHours(-1) && s.Start < until).Select(Describe).ToList();
            return JsonSerializer.Serialize(new { channel = channelId, items }, Json);
        }
    }
}
