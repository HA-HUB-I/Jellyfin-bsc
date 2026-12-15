using System;
using System.IO;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.BulsatcomChannel.Epg;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel.Api
{
    /// <summary>
    /// API controller for Bulsatcom channel streaming redirects
    /// </summary>
    [ApiController]
    [Route("Plugins/Bulsatcom")]
    public class BulsatcomController : ControllerBase
    {
        private readonly ILogger<BulsatcomController> _logger;
        private readonly ITaskManager _taskManager;

        public BulsatcomController(ILogger<BulsatcomController> logger, ITaskManager taskManager)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));
        }

        /// <summary>
        /// Serves active Bulsatcom HLS stream playlist (or redirects to CDN if HLS proxy is disabled)
        /// </summary>
        [HttpGet("Stream/{channelId}")]
        [HttpGet("Stream/{channelId}.m3u8")]
        [HttpGet("Live/{channelId}.m3u8")]
        public async Task<IActionResult> GetStream(string channelId)
        {
            if (string.IsNullOrEmpty(channelId))
            {
                return BadRequest("Channel ID is required");
            }

            if (channelId.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                channelId = channelId.Substring(0, channelId.Length - 5);
            }

            _logger.LogInformation("Streaming request received for Bulsatcom channel ID: {ChannelId}", channelId);

            if (Plugin.Instance == null)
            {
                _logger.LogError("Bulsatcom plugin instance is null");
                return StatusCode(500, "Plugin not initialized");
            }

            try
            {
                if (Plugin.Instance.Configuration.EnableHlsProxy)
                {
                    var playlist = await Plugin.Instance.GetHlsPlaylistAsync(channelId, _logger, HttpContext.RequestAborted);
                    if (string.IsNullOrEmpty(playlist))
                    {
                        _logger.LogWarning("HLS playlist not available for channel ID: {ChannelId}", channelId);
                        return NotFound($"Channel {channelId} stream not found");
                    }

                    Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                    Response.Headers["Pragma"] = "no-cache";
                    Response.Headers["Expires"] = "0";
                    Response.Headers["Access-Control-Allow-Origin"] = "*";
                    return Content(playlist, "application/vnd.apple.mpegurl", System.Text.Encoding.UTF8);
                }

                var streamUrl = await Plugin.Instance.GetStreamUrlAsync(channelId, _logger, HttpContext.RequestAborted);
                
                if (string.IsNullOrEmpty(streamUrl))
                {
                    _logger.LogWarning("Stream URL not found for channel ID: {ChannelId}", channelId);
                    return NotFound($"Channel {channelId} stream not found");
                }

                _logger.LogInformation("Redirecting channel {ChannelId} to: {StreamUrl}", channelId, streamUrl);
                return Redirect(streamUrl);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while serving stream for channel ID: {ChannelId}", channelId);
                return StatusCode(500, ex.Message);
            }
        }

        /// <summary>
        /// Serves persistent channel logo image from local storage
        /// </summary>
        [HttpGet("Logos/{logoName}")]
        public IActionResult GetLogo(string logoName)
        {
            if (Plugin.Instance == null)
            {
                return NotFound();
            }

            var safeName = Path.GetFileName(logoName);
            if (!safeName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                safeName += ".png";
            }

            var logoPath = Path.Combine(Plugin.Instance.DataFolderPath, "logos", safeName);
            if (System.IO.File.Exists(logoPath))
            {
                Response.Headers["Cache-Control"] = "public, max-age=31536000";
                return PhysicalFile(logoPath, "image/png");
            }

            return NotFound();
        }

        /// <summary>
        /// Poster card for a programme that has no real poster (rendered once, then served from disk).
        /// </summary>
        [HttpGet("Poster")]
        public IActionResult GetPosterCard([FromQuery] string? c, [FromQuery] string? t)
        {
            if (Plugin.Instance == null || string.IsNullOrWhiteSpace(t))
            {
                return NotFound();
            }

            var channel = Path.GetFileName(c ?? string.Empty);
            var title = t.Length > 150 ? t.Substring(0, 150) : t;
            if (channel.Length > 80)
            {
                return BadRequest();
            }

            var dir = Path.Combine(Plugin.Instance.DataFolderPath, "poster_cards");
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(channel + "|" + title))).ToLowerInvariant();
            var file = Path.Combine(dir, hash + ".png");

            try
            {
                if (!System.IO.File.Exists(file))
                {
                    Directory.CreateDirectory(dir);
                    var logo = Path.Combine(Plugin.Instance.DataFolderPath, "logos", channel + ".png");
                    var bytes = PosterCard.Render(title, Plugin.Instance.GetCachedChannelTitle(channel) ?? channel, string.Empty, logo);
                    var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    System.IO.File.WriteAllBytes(tmp, bytes);
                    System.IO.File.Move(tmp, file, true);
                }
                else
                {
                    System.IO.File.SetLastAccessTimeUtc(file, DateTime.UtcNow);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not render poster card for '{Title}'", title);
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "public, max-age=86400";
            return PhysicalFile(file, "image/png");
        }

        /// <summary>
        /// Current and next programme for every channel, computed at request time (any signed-in user).
        /// </summary>
        [HttpGet("NowNext")]
        [Authorize]
        public IActionResult GetNowNext()
        {
            if (Plugin.Instance == null)
            {
                return NotFound();
            }

            var json = EpgSnapshot.NowNextJson(Plugin.Instance);
            if (json == null)
            {
                return NotFound("The EPG has not been generated yet");
            }

            Response.Headers["Cache-Control"] = "no-cache";
            return Content(json, "application/json", System.Text.Encoding.UTF8);
        }

        /// <summary>The schedule of one channel for the next hours (any signed-in user).</summary>
        [HttpGet("Schedule")]
        [Authorize]
        public IActionResult GetSchedule([FromQuery] string channel, [FromQuery] int hours = 24)
        {
            if (Plugin.Instance == null || string.IsNullOrWhiteSpace(channel))
            {
                return NotFound();
            }

            var json = EpgSnapshot.ScheduleJson(Plugin.Instance, channel, hours);
            if (json == null)
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "no-cache";
            return Content(json, "application/json", System.Text.Encoding.UTF8);
        }

        /// <summary>Numbers for the settings page (administrators only).</summary>
        [HttpGet("Status")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetStatus()
        {
            if (Plugin.Instance == null)
            {
                return NotFound();
            }

            var data = Plugin.Instance.DataFolderPath;
            var (entries, hits) = PosterResolver.ReadStats(data);
            var cards = Path.Combine(data, "poster_cards");
            var cardFiles = Directory.Exists(cards) ? new DirectoryInfo(cards).GetFiles("*.png") : Array.Empty<FileInfo>();
            var epg = Path.Combine(data, Plugin.Instance.Configuration.EpgFileName);
            var schedule = Path.Combine(data, "bulsat_schedule.json");

            var result = new
            {
                epgGenerated = System.IO.File.Exists(epg) ? System.IO.File.GetLastWriteTimeUtc(epg).ToString("o") : null,
                posterTitlesChecked = entries,
                posterHits = hits,
                cardFiles = cardFiles.Length,
                cardMegabytes = Math.Round(cardFiles.Sum(f => f.Length) / 1048576.0, 1),
                scheduleCacheUpdated = System.IO.File.Exists(schedule) ? System.IO.File.GetLastWriteTimeUtc(schedule).ToString("o") : null
            };

            return Content(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), "application/json");
        }

        /// <summary>Runs one of the plugin's tasks or clears a cache (administrators only).</summary>
        [HttpPost("Actions/{name}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult RunAction(string name)
        {
            if (Plugin.Instance == null)
            {
                return NotFound();
            }

            switch (name)
            {
                case "poster-lookup":
                    _taskManager.QueueScheduledTask<BulsatcomPosterTask>();
                    break;
                case "regenerate":
                    _taskManager.QueueScheduledTask<BulsatcomScheduledTask>();
                    break;
                case "snapshot":
                    _taskManager.QueueScheduledTask<BulsatcomSchedulePollTask>();
                    break;
                case "clear-cards":
                    var dir = Path.Combine(Plugin.Instance.DataFolderPath, "poster_cards");
                    if (Directory.Exists(dir))
                    {
                        foreach (var f in Directory.GetFiles(dir, "*.png"))
                        {
                            System.IO.File.Delete(f);
                        }
                    }

                    break;
                case "clear-poster-cache":
                    var cache = Path.Combine(Plugin.Instance.DataFolderPath, "posters_cache.json");
                    if (System.IO.File.Exists(cache))
                    {
                        System.IO.File.Delete(cache);
                    }

                    Plugin.Instance.Posters = null;
                    break;
                default:
                    return BadRequest("Unknown action");
            }

            return NoContent();
        }
    }
}
