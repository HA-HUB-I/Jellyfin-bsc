using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel.Epg
{
    /// <summary>One programme as reported by Bulsatcom itself (the authoritative source for what is on air).</summary>
    public class StoredProgramme
    {
        public string Start { get; set; } = string.Empty;
        public string Stop { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public string? Image { get; set; }

        [JsonIgnore]
        public DateTimeOffset StartUtc => EpgEnricher.TryParseXmltvTime(Start, out var v) ? v.ToUniversalTime() : DateTimeOffset.MinValue;

        [JsonIgnore]
        public DateTimeOffset StopUtc => EpgEnricher.TryParseXmltvTime(Stop, out var v) ? v.ToUniversalTime() : DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Local cache of the programmes Bulsatcom reports (current from /live, current+next from /epg/short).
    /// Snapshots taken over time accumulate here, so the plugin keeps a reliable schedule even though the
    /// Bulsatcom API only ever exposes "now and next".
    /// </summary>
    public class ScheduleStore
    {
        private static readonly TimeSpan KeepPast = TimeSpan.FromHours(3);

        private readonly ILogger _logger;
        private readonly string _path;
        private readonly object _lock = new object();
        private Dictionary<string, List<StoredProgramme>> _byChannel = new Dictionary<string, List<StoredProgramme>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _polled = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private bool _dirty;

        public ScheduleStore(ILogger logger, string dataFolder)
        {
            _logger = logger;
            _path = Path.Combine(dataFolder, "bulsat_schedule.json");
            Load();
        }

        private void Load()
        {
            try
            {
                if (File.Exists(_path))
                {
                    var map = JsonSerializer.Deserialize<Dictionary<string, List<StoredProgramme>>>(File.ReadAllText(_path));
                    if (map != null)
                    {
                        _byChannel = new Dictionary<string, List<StoredProgramme>>(map, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the Bulsatcom schedule cache, starting empty");
            }
        }

        public void Save()
        {
            lock (_lock)
            {
                if (!_dirty)
                {
                    return;
                }

                try
                {
                    var tmp = _path + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(_byChannel));
                    File.Move(tmp, _path, true);
                    _dirty = false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not save the Bulsatcom schedule cache");
                }
            }
        }

        /// <summary>Adds or updates a programme (keyed by channel and start). Returns true when something changed.</summary>
        public bool Upsert(string epgName, StoredProgramme p)
        {
            if (string.IsNullOrWhiteSpace(epgName) || string.IsNullOrWhiteSpace(p.Title) ||
                p.StartUtc == DateTimeOffset.MinValue || p.StopUtc <= p.StartUtc)
            {
                return false;
            }

            lock (_lock)
            {
                if (!_byChannel.TryGetValue(epgName, out var list))
                {
                    _byChannel[epgName] = list = new List<StoredProgramme>();
                }

                var existing = list.FirstOrDefault(x => Math.Abs((x.StartUtc - p.StartUtc).TotalSeconds) < 60);
                if (existing == null)
                {
                    list.Add(p);
                }
                else if (existing.Title == p.Title && existing.Stop == p.Stop && existing.Description == p.Description &&
                         existing.Season == p.Season && existing.Episode == p.Episode)
                {
                    return false;
                }
                else
                {
                    list[list.IndexOf(existing)] = p;
                }

                _dirty = true;
                return true;
            }
        }

        /// <summary>Programmes of a channel that have not ended more than a few hours ago, ordered by start.</summary>
        public List<StoredProgramme> Get(string epgName, DateTimeOffset now)
        {
            lock (_lock)
            {
                return _byChannel.TryGetValue(epgName, out var list)
                    ? list.Where(p => p.StopUtc > now - KeepPast).OrderBy(p => p.StartUtc).ToList()
                    : new List<StoredProgramme>();
            }
        }

        public bool NeedsPoll(string epgName, TimeSpan ttl)
        {
            lock (_lock)
            {
                return !_polled.TryGetValue(epgName, out var at) || DateTime.UtcNow - at > ttl;
            }
        }

        public void MarkPolled(string epgName)
        {
            lock (_lock)
            {
                _polled[epgName] = DateTime.UtcNow;
            }
        }

        public void Prune(DateTimeOffset now)
        {
            lock (_lock)
            {
                foreach (var list in _byChannel.Values)
                {
                    if (list.RemoveAll(p => p.StopUtc < now - KeepPast) > 0)
                    {
                        _dirty = true;
                    }
                }
            }
        }
    }
}
