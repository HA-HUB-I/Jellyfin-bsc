using System;
using System.IO;
using System.Threading.Tasks;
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

        public BulsatcomController(ILogger<BulsatcomController> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
    }
}
