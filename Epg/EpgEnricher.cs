using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel.Epg
{
    /// <summary>
    /// Post-processes the generated XMLTV: fills channels that only have a single (current) entry with
    /// the next programme from Bulsatcom, adds a poster/icon to every programme and writes a small
    /// "now / next" JSON per channel.
    /// </summary>
    public class EpgEnricher
    {
        private static readonly TimeSpan NowNextTtl = TimeSpan.FromMinutes(30);
        private static readonly ConcurrentDictionary<string, (DateTime At, List<BulsatcomNowNextProgramme> Items)> NowNextCache = new();

        private readonly ILogger _logger;
        private readonly string _baseUrl;
        private readonly PosterResolver? _posters;

        public EpgEnricher(ILogger logger, string baseUrl, PosterResolver? posters)
        {
            _logger = logger;
            _baseUrl = baseUrl;
            _posters = posters;
        }

        // ---------------------------------------------------------------- XMLTV time helpers

        public static bool TryParseXmltvTime(string? s, out DateTimeOffset value)
        {
            value = default;
            if (string.IsNullOrWhiteSpace(s) || s.Length < 14)
            {
                return false;
            }

            if (!DateTime.TryParseExact(s.Substring(0, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                return false;
            }

            var offset = TimeSpan.Zero;
            var rest = s.Substring(14).Trim();
            if (rest.Length >= 5 && (rest[0] == '+' || rest[0] == '-') &&
                int.TryParse(rest.Substring(1, 2), out var hh) && int.TryParse(rest.Substring(3, 2), out var mm))
            {
                offset = new TimeSpan(hh, mm, 0);
                if (rest[0] == '-')
                {
                    offset = -offset;
                }
            }

            value = new DateTimeOffset(local, offset);
            return true;
        }

        // ---------------------------------------------------------------- 1. Bulsatcom schedule cache

        private static string FormatXmltv(DateTimeOffset utc, string offsetSuffix)
        {
            var offset = TimeSpan.Zero;
            if (offsetSuffix.Length >= 5 && int.TryParse(offsetSuffix.Substring(1, 2), out var hh) && int.TryParse(offsetSuffix.Substring(3, 2), out var mm))
            {
                offset = new TimeSpan(hh, mm, 0);
                if (offsetSuffix[0] == '-')
                {
                    offset = -offset;
                }
            }

            return utc.ToOffset(offset).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " " + offsetSuffix;
        }

        private static string OffsetOf(string? xmltvTime) =>
            !string.IsNullOrEmpty(xmltvTime) && xmltvTime.Length >= 20 ? xmltvTime.Substring(15, 5) : "+0000";

        /// <summary>Stores the programme /live reports as currently on air for every channel.</summary>
        public int IngestCurrent(IEnumerable<BulsatcomChannel> channels, ScheduleStore store)
        {
            int changed = 0;
            foreach (var c in channels)
            {
                if (string.IsNullOrEmpty(c.EpgName) || string.IsNullOrWhiteSpace(c.ProgramTitle) ||
                    string.IsNullOrWhiteSpace(c.EffectiveStart) || string.IsNullOrWhiteSpace(c.EffectiveStop))
                {
                    continue;
                }

                if (store.Upsert(c.EpgName!, new StoredProgramme
                {
                    Start = c.EffectiveStart!,
                    Stop = c.EffectiveStop!,
                    Title = c.ProgramTitle!,
                    Description = c.EffectiveDescription
                }))
                {
                    changed++;
                }
            }

            return changed;
        }

        /// <summary>
        /// Asks Bulsatcom "now and next" for every channel whose cache is older than <paramref name="ttl"/> (throttled)
        /// and stores the answers. Returns the number of new or changed programmes.
        /// </summary>
        public async Task<int> PollNowNextAsync(
            IReadOnlyCollection<BulsatcomChannel> channels,
            string? session,
            ScheduleStore store,
            TimeSpan ttl,
            TimeSpan maxDuration,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(session))
            {
                _logger.LogInformation("No cached Bulsatcom session, skipping now/next poll");
                return 0;
            }

            var client = new BulsatcomApiClient(_logger);
            var started = DateTime.UtcNow;
            int calls = 0, changed = 0;

            foreach (var channel in channels)
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow - started > maxDuration)
                {
                    break;
                }

                var epgName = channel.EpgName;
                if (string.IsNullOrEmpty(epgName) || !store.NeedsPoll(epgName, ttl))
                {
                    continue;
                }

                try
                {
                    var items = await client.GetNowNextAsync(session, epgName, ct).ConfigureAwait(false);
                    store.MarkPolled(epgName);
                    calls++;
                    foreach (var item in items)
                    {
                        if (string.IsNullOrWhiteSpace(item.Start) || string.IsNullOrWhiteSpace(item.Stop) || string.IsNullOrWhiteSpace(item.Title))
                        {
                            continue;
                        }

                        if (store.Upsert(epgName, new StoredProgramme
                        {
                            Start = item.Start!,
                            Stop = item.Stop!,
                            Title = item.Title!,
                            Description = !string.IsNullOrWhiteSpace(item.LongDescription) ? item.LongDescription : item.Description,
                            Season = item.Season,
                            Episode = item.Episode,
                            Image = string.IsNullOrWhiteSpace(item.Image) ? null : item.Image
                        }))
                        {
                            changed++;
                        }
                    }

                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    _logger.LogWarning("Bulsatcom session rejected while polling now/next, stopping");
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "now/next failed for {Channel}", epgName);
                }
            }

            store.Prune(DateTimeOffset.UtcNow);
            _logger.LogInformation("Bulsatcom schedule cache: {Calls} now/next calls, {Changed} programmes new or changed", calls, changed);
            return changed;
        }

        private sealed class ExtProg
        {
            public XElement El { get; set; } = null!;
            public DateTimeOffset Start { get; set; }
            public DateTimeOffset Stop { get; set; }
            public string Title => El.Element("title")?.Value ?? string.Empty;

            public void Write()
            {
                El.SetAttributeValue("start", FormatXmltv(Start, OffsetOf((string?)El.Attribute("start"))));
                El.SetAttributeValue("stop", FormatXmltv(Stop, OffsetOf((string?)El.Attribute("stop"))));
            }
        }

        private static bool SameShow(string a, string b)
        {
            var ka = PosterResolver.Key(a);
            var kb = PosterResolver.Key(b);
            if (ka.Length == 0 || kb.Length == 0)
            {
                return false;
            }

            if (ka == kb)
            {
                return true;
            }

            var (shorter, longer) = ka.Length <= kb.Length ? (ka, kb) : (kb, ka);
            return shorter.Length >= 5 && longer.StartsWith(shorter, StringComparison.Ordinal);
        }

        private XElement BuildProgramme(string epgName, string? genre, StoredProgramme item, Action<XElement> enhance)
        {
            var prog = new XElement("programme",
                new XAttribute("start", item.Start),
                new XAttribute("stop", item.Stop),
                new XAttribute("channel", epgName),
                new XElement("title", new XAttribute("lang", "bg"), item.Title));

            if (!string.IsNullOrWhiteSpace(item.Description))
            {
                prog.Add(new XElement("desc", new XAttribute("lang", "bg"), item.Description));
            }

            if (!string.IsNullOrWhiteSpace(genre))
            {
                prog.Add(new XElement("category", new XAttribute("lang", "bg"), genre));
            }

            if (item.Season.HasValue || item.Episode.HasValue)
            {
                var s = item.Season.HasValue ? (item.Season.Value - 1).ToString(CultureInfo.InvariantCulture) : string.Empty;
                var e = item.Episode.HasValue ? (item.Episode.Value - 1).ToString(CultureInfo.InvariantCulture) : string.Empty;
                prog.Add(new XElement("episode-num", new XAttribute("system", "xmltv_ns"), $"{s}.{e}."));
            }

            if (!string.IsNullOrWhiteSpace(item.Image))
            {
                prog.Add(new XElement("icon", new XAttribute("src", item.Image)));
            }

            enhance(prog);
            return prog;
        }

        /// <summary>
        /// Makes Bulsatcom the authority for what is on air: where the external guide disagrees with the
        /// cached Bulsatcom programmes (different show or a shifted start), the Bulsatcom entries replace the
        /// overlapping external ones, and when the same show appears with a different start time the rest of
        /// the external day is shifted by that difference.
        /// </summary>
        public (int Channels, int Shifted, int Added) Reconcile(
            XElement tv,
            IReadOnlyCollection<BulsatcomChannel> channels,
            ScheduleStore store,
            Action<XElement> enhance)
        {
            var now = DateTimeOffset.UtcNow;
            int fixedChannels = 0, shifted = 0, added = 0;

            var byChannel = new Dictionary<string, List<ExtProg>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in tv.Elements("programme").ToList())
            {
                if (!TryParseXmltvTime((string?)p.Attribute("start"), out var a) || !TryParseXmltvTime((string?)p.Attribute("stop"), out var b))
                {
                    continue;
                }

                var ch = (string?)p.Attribute("channel") ?? string.Empty;
                if (!byChannel.TryGetValue(ch, out var l))
                {
                    byChannel[ch] = l = new List<ExtProg>();
                }

                l.Add(new ExtProg { El = p, Start = a.ToUniversalTime(), Stop = b.ToUniversalTime() });
            }

            foreach (var channel in channels)
            {
                var epg = channel.EpgName;
                if (string.IsNullOrEmpty(epg))
                {
                    continue;
                }

                var known = store.Get(epg, now);
                if (known.Count == 0)
                {
                    continue;
                }

                var ext = byChannel.TryGetValue(epg, out var el) ? el : new List<ExtProg>();
                bool Matched(StoredProgramme k) => ext.Any(e => SameShow(e.Title, k.Title) && Math.Abs((e.Start - k.StartUtc).TotalMinutes) <= 2);
                if (known.All(Matched))
                {
                    continue;
                }

                // Same show, different start: shift the external schedule from that point on.
                foreach (var k in known.OrderBy(x => Math.Abs((x.StartUtc - now).TotalMinutes)))
                {
                    var anchor = ext.Where(e => SameShow(e.Title, k.Title) && Math.Abs((e.Start - k.StartUtc).TotalHours) <= 4)
                                    .OrderBy(e => Math.Abs((e.Start - k.StartUtc).TotalMinutes)).FirstOrDefault();
                    if (anchor == null)
                    {
                        continue;
                    }

                    var delta = k.StartUtc - anchor.Start;
                    if (Math.Abs(delta.TotalMinutes) > 2 && Math.Abs(delta.TotalMinutes) <= 180)
                    {
                        var from = anchor.Start;
                        foreach (var e in ext.Where(x => x.Start >= from))
                        {
                            e.Start += delta;
                            e.Stop += delta;
                            e.Write();
                        }

                        shifted++;
                    }

                    break;
                }

                // Whatever still does not match is replaced by the Bulsatcom programme.
                bool touched = false;
                foreach (var k in known.Where(x => !Matched(x)))
                {
                    var a = k.StartUtc;
                    var b = k.StopUtc;
                    foreach (var e in ext.ToList())
                    {
                        if (e.Stop <= a || e.Start >= b)
                        {
                            continue;
                        }

                        if (e.Start >= a && e.Stop <= b)
                        {
                            e.El.Remove();
                            ext.Remove(e);
                        }
                        else if (e.Start < a)
                        {
                            e.Stop = a;
                            e.Write();
                        }
                        else
                        {
                            e.Start = b;
                            e.Write();
                        }
                    }

                    var el2 = BuildProgramme(epg, channel.Genre, k, enhance);
                    tv.Add(el2);
                    ext.Add(new ExtProg { El = el2, Start = a, Stop = b });
                    added++;
                    touched = true;
                }

                if (touched)
                {
                    fixedChannels++;
                }
            }

            _logger.LogInformation("EPG reconcile: {Channels} channels corrected from Bulsatcom, {Shifted} schedules shifted, {Added} programmes inserted",
                fixedChannels, shifted, added);
            return (fixedChannels, shifted, added);
        }

        // ---------------------------------------------------------------- 2. posters

        /// <summary>Gives every programme without an icon a poster: a cached real one, or a generated card.</summary>
        public (int Real, int Card) AddPosterIcons(XElement tv, IReadOnlyDictionary<string, string> channelTitles)
        {
            int real = 0, card = 0;
            foreach (var prog in tv.Elements("programme"))
            {
                if (prog.Element("icon") != null)
                {
                    continue;
                }

                var title = prog.Element("title")?.Value;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var url = _posters?.GetCachedUrl(title);
                if (url != null)
                {
                    real++;
                }
                else
                {
                    var epg = (string?)prog.Attribute("channel") ?? string.Empty;
                    var t = PosterResolver.BaseTitle(title);
                    url = $"{_baseUrl}/Plugins/Bulsatcom/Poster?c={Uri.EscapeDataString(epg)}&t={Uri.EscapeDataString(t.Length > 0 ? t : title)}";
                    card++;
                }

                prog.Add(new XElement("icon", new XAttribute("src", url)));
            }

            return (real, card);
        }

        // ---------------------------------------------------------------- 3. now / next json

        private sealed record Slot(XElement El, DateTimeOffset Start, DateTimeOffset Stop);

        public void WriteNowNext(XElement tv, IReadOnlyCollection<BulsatcomChannel> channels, string path)
        {
            var now = DateTimeOffset.UtcNow;
            var slots = new Dictionary<string, List<Slot>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in tv.Elements("programme"))
            {
                if (!TryParseXmltvTime((string?)p.Attribute("start"), out var start) ||
                    !TryParseXmltvTime((string?)p.Attribute("stop"), out var stop) || stop <= now)
                {
                    continue;
                }

                var ch = (string?)p.Attribute("channel") ?? string.Empty;
                if (!slots.TryGetValue(ch, out var list))
                {
                    slots[ch] = list = new List<Slot>();
                }

                list.Add(new Slot(p, start, stop));
            }

            object? Describe(Slot? x)
            {
                if (x == null)
                {
                    return null;
                }

                return new
                {
                    title = x.El.Element("title")?.Value,
                    description = x.El.Element("desc")?.Value,
                    start = x.Start.ToString("o", CultureInfo.InvariantCulture),
                    stop = x.Stop.ToString("o", CultureInfo.InvariantCulture),
                    poster = x.El.Element("icon")?.Attribute("src")?.Value,
                    category = x.El.Elements("category").Select(c => c.Value).FirstOrDefault()
                };
            }

            var result = channels.Select(c =>
            {
                var two = slots.TryGetValue(c.EpgName ?? string.Empty, out var l)
                    ? l.OrderBy(x => x.Start).Take(2).ToList()
                    : new List<Slot>();
                var first = two.FirstOrDefault();
                var isNow = first != null && first.Start <= now;
                return new
                {
                    id = c.EpgName,
                    number = c.ChannelId,
                    title = c.Title,
                    genre = c.Genre,
                    logo = $"{_baseUrl}/Plugins/Bulsatcom/Logos/{c.EpgName}.png",
                    now = Describe(isNow ? first : null),
                    next = Describe(isNow ? two.Skip(1).FirstOrDefault() : first)
                };
            }).ToList();

            var json = JsonSerializer.Serialize(
                new { generated = now.ToString("o", CultureInfo.InvariantCulture), channels = result },
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
    }
}
