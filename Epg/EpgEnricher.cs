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

        // ---------------------------------------------------------------- 1. fill the "next" programme

        /// <summary>
        /// For every channel that has fewer than two upcoming programmes in the XMLTV, asks the Bulsatcom
        /// "nownext" endpoint (throttled, cached) and adds what is missing. Returns the number of programmes added.
        /// </summary>
        public async Task<int> FillUpcomingAsync(
            XElement tv,
            IReadOnlyCollection<BulsatcomChannel> channels,
            string? session,
            Action<XElement> enhanceCategories,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(session))
            {
                _logger.LogInformation("No cached Bulsatcom session, skipping now/next supplement");
                return 0;
            }

            var now = DateTimeOffset.UtcNow;
            var upcoming = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var starts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in tv.Elements("programme"))
            {
                var ch = (string?)p.Attribute("channel") ?? string.Empty;
                starts.Add(ch + "|" + (string?)p.Attribute("start"));
                if (TryParseXmltvTime((string?)p.Attribute("stop"), out var stop) && stop > now)
                {
                    upcoming[ch] = upcoming.GetValueOrDefault(ch) + 1;
                }
            }

            var todo = channels
                .Where(c => !string.IsNullOrEmpty(c.EpgName) && upcoming.GetValueOrDefault(c.EpgName!) < 2)
                .ToList();
            if (todo.Count == 0)
            {
                return 0;
            }

            var client = new BulsatcomApiClient(_logger);
            var started = DateTime.UtcNow;
            int added = 0, calls = 0;

            foreach (var channel in todo)
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow - started > TimeSpan.FromSeconds(120))
                {
                    break;
                }

                var epgName = channel.EpgName!;
                List<BulsatcomNowNextProgramme> items;
                if (NowNextCache.TryGetValue(epgName, out var cached) && DateTime.UtcNow - cached.At < NowNextTtl)
                {
                    items = cached.Items;
                }
                else
                {
                    try
                    {
                        items = await client.GetNowNextAsync(session, epgName, ct).ConfigureAwait(false);
                        NowNextCache[epgName] = (DateTime.UtcNow, items);
                        calls++;
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        _logger.LogWarning("Bulsatcom session rejected while fetching now/next, stopping supplement");
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "now/next failed for {Channel}", epgName);
                        continue;
                    }
                }

                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Start) || string.IsNullOrWhiteSpace(item.Stop) ||
                        !starts.Add(epgName + "|" + item.Start))
                    {
                        continue;
                    }

                    var prog = new XElement("programme",
                        new XAttribute("start", item.Start),
                        new XAttribute("stop", item.Stop),
                        new XAttribute("channel", epgName),
                        new XElement("title", new XAttribute("lang", "bg"), item.Title));

                    var desc = !string.IsNullOrWhiteSpace(item.LongDescription) ? item.LongDescription : item.Description;
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        prog.Add(new XElement("desc", new XAttribute("lang", "bg"), desc));
                    }

                    if (!string.IsNullOrWhiteSpace(channel.Genre))
                    {
                        prog.Add(new XElement("category", new XAttribute("lang", "bg"), channel.Genre));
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

                    enhanceCategories(prog);
                    tv.Add(prog);
                    added++;
                }
            }

            _logger.LogInformation("Now/next supplement: {Channels} channels needed it, {Calls} API calls, {Added} programmes added",
                todo.Count, calls, added);
            return added;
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
