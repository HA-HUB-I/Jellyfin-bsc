using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.BulsatcomChannel.Configuration;
using Jellyfin.Plugin.BulsatcomChannel.Epg;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel
{
    /// <summary>
    /// Represents an active channel stream session managed by the HLS playlist proxy.
    /// </summary>
    public class ActiveStreamSession
    {
        public string ChannelId { get; set; } = string.Empty;
        public string? BaseCdnUrl { get; set; }
        public string? ChunksUrl { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.MinValue;
        public DateTime LastManifestFetch { get; set; } = DateTime.MinValue;
        public string? CachedManifest { get; set; }
        public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);
    }

    /// <summary>
    /// Minimal Bulsatcom plugin for Jellyfin - focused on stability
    /// </summary>
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IDisposable
    {
        public override string Name => "Bulsatcom File Generator";
        public override Guid Id => Guid.Parse("f996e2e1-3335-4b39-adf2-417d38b18b6d");
        public override string Description => "Generates M3U and EPG files from Bulsatcom IPTV service";

        public static Plugin? Instance { get; private set; }

        /// <summary>Poster lookup cache/resolver, created lazily by the scheduled tasks.</summary>
        public PosterResolver? Posters { get; set; }

        /// <summary>Local cache of the programmes Bulsatcom itself reports.</summary>
        public ScheduleStore? Schedule { get; set; }

        public string? GetCachedChannelTitle(string epgName)
        {
            lock (_cacheLock)
            {
                return _cachedChannels?.FirstOrDefault(c => string.Equals(c.EpgName, epgName, StringComparison.OrdinalIgnoreCase))?.Title;
            }
        }

        /// <summary>The last Bulsatcom API session obtained while fetching channels (may be null or stale).</summary>
        public string? CachedSession
        {
            get
            {
                lock (_cacheLock)
                {
                    return _cachedSession;
                }
            }
        }
        private bool _disposed = false;

        private readonly object _cacheLock = new object();
        private readonly SemaphoreSlim _channelRefreshSemaphore = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, ActiveStreamSession> _activeStreamSessions = new();
        private string? _cachedSession;
        private List<BulsatcomChannel>? _cachedChannels;
        private DateTime _lastCacheTime = DateTime.MinValue;

        private static readonly HttpClient _probeClient = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        private static readonly HttpClient _hlsProxyClient = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        static Plugin()
        {
            _hlsProxyClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
        }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        /// <summary>
        /// Validates that a stream URL is reachable, returns 200 OK, and does not redirect to /no_access/limits.
        /// </summary>
        public async Task<bool> IsStreamUrlValidAsync(string streamUrl, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                return false;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, streamUrl);
                using var response = await _probeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return true;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Found ||
                    response.StatusCode == System.Net.HttpStatusCode.Redirect ||
                    response.StatusCode == System.Net.HttpStatusCode.MovedPermanently)
                {
                    var location = response.Headers.Location?.ToString() ?? string.Empty;
                    if (location.Contains("no_access", StringComparison.OrdinalIgnoreCase) ||
                        location.Contains("limits", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    return true;
                }

                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Gets the active Bulsatcom stream URL, ensuring fresh token validity and automatic recovery.
        /// </summary>
        public async Task<string?> GetStreamUrlAsync(string channelId, ILogger logger, CancellationToken cancellationToken, bool forceRefresh = false)
        {
            // Stream tokens on Bulsatcom CDN have ~60min lifespan.
            // Using a short stream cache TTL (e.g. 5 minutes) ensures that any stream start or
            // automatic reconnect after a session timeout always receives a fresh, active token.
            var streamCacheTtl = forceRefresh ? TimeSpan.Zero : TimeSpan.FromMinutes(5);
            var channels = await GetChannelsWithCacheAsync(logger, cancellationToken, streamCacheTtl, forceRefresh).ConfigureAwait(false);
            var channel = channels.FirstOrDefault(c => c.ChannelId == channelId);
            var streamUrl = channel?.Sources;

            // Pre-validate the stream URL with a fast HEAD probe to catch expired tokens or dead CDN nodes (skip probe if already force refreshed)
            bool isValid = forceRefresh 
                ? !string.IsNullOrEmpty(streamUrl)
                : (!string.IsNullOrEmpty(streamUrl) && await IsStreamUrlValidAsync(streamUrl, cancellationToken).ConfigureAwait(false));

            if (!isValid)
            {
                logger.LogWarning("Stream URL for channel ID {ChannelId} is expired, unreachable, or returned no_access. Forcing fresh re-authentication and channel fetch...", channelId);

                // Force an immediate refresh from Bulsatcom API
                channels = await GetChannelsWithCacheAsync(logger, cancellationToken, TimeSpan.Zero, forceRefresh: true).ConfigureAwait(false);
                channel = channels.FirstOrDefault(c => c.ChannelId == channelId);
                streamUrl = channel?.Sources;

                if (!string.IsNullOrEmpty(streamUrl))
                {
                    logger.LogInformation("Successfully acquired fresh stream URL for channel ID {ChannelId} after refresh.", channelId);
                }
            }

            return streamUrl;
        }

        /// <summary>
        /// Serves an HLS media playlist with rewritten absolute CDN URLs and transparent background token rotation.
        /// Prevents FFmpeg and client players from closing after Bulsatcom's 60-minute token expiration.
        /// </summary>
        public async Task<string?> GetHlsPlaylistAsync(string channelId, ILogger logger, CancellationToken cancellationToken)
        {
            var session = _activeStreamSessions.GetOrAdd(channelId, id => new ActiveStreamSession { ChannelId = id });

            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var now = DateTime.UtcNow;

                // 1. Throttle: Return cached manifest if requested within 1.5 seconds (prevents rapid redundant fetches)
                if (!string.IsNullOrEmpty(session.CachedManifest) && (now - session.LastManifestFetch) < TimeSpan.FromMilliseconds(1500))
                {
                    return session.CachedManifest;
                }

                // 2. Proactive refresh: Bulsatcom tokens expire after 60 minutes.
                // Rotating at 50 minutes guarantees the stream never encounters a 403 cutoff.
                if (string.IsNullOrEmpty(session.ChunksUrl) || (now - session.CreatedAt) > TimeSpan.FromMinutes(50))
                {
                    logger.LogInformation("Establishing/Rotating HLS stream session for channel ID {ChannelId} (Session age: {Age:F0}s)",
                        channelId, (now - session.CreatedAt).TotalSeconds);
                    await InitializeStreamSessionAsync(session, logger, cancellationToken, forceRefresh: session.ChunksUrl != null).ConfigureAwait(false);
                }

                // 3. Fetch active chunks manifest from Bulsatcom CDN
                string? rawManifest = null;
                try
                {
                    using var response = await _hlsProxyClient.GetAsync(session.ChunksUrl!, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        logger.LogWarning("CDN returned HTTP {StatusCode} for channel {ChannelId} chunks. Forcing session rotation...", response.StatusCode, channelId);
                        await InitializeStreamSessionAsync(session, logger, cancellationToken, forceRefresh: true).ConfigureAwait(false);
                        rawManifest = await _hlsProxyClient.GetStringAsync(session.ChunksUrl!, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        rawManifest = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error fetching chunks for channel {ChannelId}. Re-authenticating session...", channelId);
                    await InitializeStreamSessionAsync(session, logger, cancellationToken, forceRefresh: true).ConfigureAwait(false);
                    rawManifest = await _hlsProxyClient.GetStringAsync(session.ChunksUrl!, cancellationToken).ConfigureAwait(false);
                }

                if (string.IsNullOrEmpty(rawManifest))
                {
                    return null;
                }

                // 4. Rewrite relative TS segment URLs to absolute CDN URLs
                var lines = rawManifest.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                var sb = new StringBuilder(rawManifest.Length + (lines.Length * (session.BaseCdnUrl?.Length ?? 64)));

                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (string.IsNullOrEmpty(trimmed))
                    {
                        continue;
                    }

                    if (!trimmed.StartsWith("#", StringComparison.Ordinal) && trimmed.Contains(".ts", StringComparison.OrdinalIgnoreCase))
                    {
                        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine(trimmed);
                        }
                        else
                        {
                            sb.AppendLine(session.BaseCdnUrl + trimmed);
                        }
                    }
                    else
                    {
                        sb.AppendLine(line);
                    }
                }

                session.CachedManifest = sb.ToString();
                session.LastManifestFetch = DateTime.UtcNow;

                // Cleanup stale sessions if cache grows large
                if (_activeStreamSessions.Count > 50)
                {
                    var staleCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(30);
                    foreach (var entry in _activeStreamSessions)
                    {
                        if (entry.Key != channelId && entry.Value.LastManifestFetch < staleCutoff)
                        {
                            _activeStreamSessions.TryRemove(entry.Key, out _);
                        }
                    }
                }

                return session.CachedManifest;
            }
            finally
            {
                session.Gate.Release();
            }
        }

        private async Task InitializeStreamSessionAsync(ActiveStreamSession session, ILogger logger, CancellationToken cancellationToken, bool forceRefresh)
        {
            var streamUrl = await GetStreamUrlAsync(session.ChannelId, logger, cancellationToken, forceRefresh).ConfigureAwait(false);
            if (string.IsNullOrEmpty(streamUrl))
            {
                throw new InvalidOperationException($"No active stream URL available for channel {session.ChannelId}");
            }

            var lastSlash = streamUrl.LastIndexOf('/');
            if (lastSlash < 0)
            {
                throw new InvalidOperationException($"Invalid stream URL format: {streamUrl}");
            }

            var baseCdnUrl = streamUrl.Substring(0, lastSlash + 1);

            // Fetch master playlist to discover the chunks.m3u8 line with session ID
            var masterContent = await _hlsProxyClient.GetStringAsync(streamUrl, cancellationToken).ConfigureAwait(false);
            var lines = masterContent.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            var chunkLine = lines.FirstOrDefault(l => l.Contains("chunks.m3u8", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(chunkLine))
            {
                throw new InvalidOperationException($"Could not locate chunks.m3u8 in master playlist for channel {session.ChannelId}");
            }

            session.BaseCdnUrl = baseCdnUrl;
            session.ChunksUrl = baseCdnUrl + chunkLine.Trim();
            session.CreatedAt = DateTime.UtcNow;
            logger.LogInformation("HLS proxy session active for channel {ChannelId}: Base={BaseCdnUrl}", session.ChannelId, session.BaseCdnUrl);
        }

        /// <summary>
        /// Fetches channels list using thread-safe caching with fallback protection.
        /// </summary>
        public Task<List<BulsatcomChannel>> GetChannelsWithCacheAsync(ILogger logger, CancellationToken cancellationToken)
        {
            return GetChannelsWithCacheAsync(logger, cancellationToken, null, false);
        }

        /// <summary>
        /// Fetches channels list using thread-safe caching with custom TTL and force refresh options.
        /// </summary>
        public async Task<List<BulsatcomChannel>> GetChannelsWithCacheAsync(
            ILogger logger, 
            CancellationToken cancellationToken, 
            TimeSpan? maxCacheAge = null, 
            bool forceRefresh = false)
        {
            var config = Configuration;
            if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password))
            {
                throw new InvalidOperationException("Bulsatcom username or password not configured.");
            }

            var cacheDuration = maxCacheAge ?? TimeSpan.FromHours(config.ChannelCacheDurationHours > 0 ? config.ChannelCacheDurationHours : 4);

            if (!forceRefresh)
            {
                lock (_cacheLock)
                {
                    if (_cachedChannels != null && _cachedChannels.Count > 0 && (DateTime.UtcNow - _lastCacheTime) < cacheDuration)
                    {
                        logger.LogInformation("Using cached Bulsatcom channels list ({Count} channels, age: {Age:F0}s, TTL: {Ttl}s)",
                            _cachedChannels.Count, (DateTime.UtcNow - _lastCacheTime).TotalSeconds, cacheDuration.TotalSeconds);
                        return _cachedChannels;
                    }
                }
            }

            await _channelRefreshSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Double-check cache inside semaphore
                if (!forceRefresh)
                {
                    lock (_cacheLock)
                    {
                        if (_cachedChannels != null && _cachedChannels.Count > 0 && (DateTime.UtcNow - _lastCacheTime) < cacheDuration)
                        {
                            return _cachedChannels;
                        }
                    }
                }

                logger.LogInformation("Channel cache expired or forced refresh (forceRefresh: {ForceRefresh}). Fetching fresh channels from Bulsatcom API.", forceRefresh);
                var apiClient = new BulsatcomApiClient(logger);
                
                string? session;
                lock (_cacheLock)
                {
                    session = forceRefresh ? null : _cachedSession;
                }

                if (string.IsNullOrEmpty(session))
                {
                    session = await apiClient.LoginAsync(config.Username, config.Password, config.OsType, cancellationToken).ConfigureAwait(false);
                }

                List<BulsatcomChannel>? channels = null;
                try
                {
                    channels = await apiClient.GetChannelsAsync(session, config.OsType, cancellationToken).ConfigureAwait(false);
                    if (channels == null || channels.Count == 0)
                    {
                        logger.LogWarning("Bulsatcom API returned 0 channels. Session may have expired silently. Re-authenticating...");
                        session = await apiClient.LoginAsync(config.Username, config.Password, config.OsType, cancellationToken).ConfigureAwait(false);
                        channels = await apiClient.GetChannelsAsync(session, config.OsType, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    logger.LogWarning(ex, "Bulsatcom session expired or unauthorized. Re-authenticating.");
                    session = await apiClient.LoginAsync(config.Username, config.Password, config.OsType, cancellationToken).ConfigureAwait(false);
                    channels = await apiClient.GetChannelsAsync(session, config.OsType, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to refresh channels from Bulsatcom API due to network or server error.");
                    lock (_cacheLock)
                    {
                        if (_cachedChannels != null && _cachedChannels.Count > 0)
                        {
                            logger.LogInformation("Preserving existing {Count} cached channels to protect ongoing streams and PVR playback.", _cachedChannels.Count);
                            return _cachedChannels;
                        }
                    }
                    throw;
                }

                if (channels != null && channels.Count > 0)
                {
                    lock (_cacheLock)
                    {
                        _cachedSession = session;
                        _cachedChannels = channels;
                        _lastCacheTime = DateTime.UtcNow;
                    }
                    return channels;
                }
                else
                {
                    lock (_cacheLock)
                    {
                        if (_cachedChannels != null && _cachedChannels.Count > 0)
                        {
                            logger.LogWarning("Bulsatcom API returned 0 channels. Preserving previous {Count} cached channels.", _cachedChannels.Count);
                            return _cachedChannels;
                        }
                    }
                    return channels ?? new List<BulsatcomChannel>();
                }
            }
            finally
            {
                _channelRefreshSemaphore.Release();
            }
        }

        /// <summary>
        /// Clears the cached session and channel list.
        /// </summary>
        public void ClearCache()
        {
            lock (_cacheLock)
            {
                _cachedChannels = null;
                _cachedSession = null;
                _lastCacheTime = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Cleanup resources when plugin is uninstalled or disabled
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    // Clean up managed resources
                    _channelRefreshSemaphore?.Dispose();
                    Instance = null;
                }
                _disposed = true;
            }
        }

        /// <summary>
        /// Public dispose method for IDisposable
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Gets the plugin configuration
        /// </summary>
        public PluginConfiguration PluginConfiguration => Configuration;

        /// <summary>
        /// Gets the configuration pages for the plugin
        /// </summary>
        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    DisplayName = "Bulsatcom Channel",
                    Name = "BulsatcomConfigPage",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                    EnableInMainMenu = true,
                    MenuSection = "livetv",
                    MenuIcon = "live_tv"
                },
                new PluginPageInfo
                {
                    DisplayName = "Bulsatcom ТВ",
                    Name = "BulsatcomTvPage",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.tvPage.html",
                    EnableInMainMenu = true,
                    MenuSection = "livetv",
                    MenuIcon = "tv"
                },
                new PluginPageInfo
                {
                    Name = "BulsatcomTvPageJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.tvPage.js"
                },
                new PluginPageInfo
                {
                    Name = "BulsatcomConfigPageJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.js"
                }
            };
        }
    }

    /// <summary>
    /// Scheduled task for generating Bulsatcom files
    /// </summary>
    public class BulsatcomScheduledTask : IScheduledTask
    {
        private readonly ILogger<BulsatcomScheduledTask> _logger;
        private readonly IServerConfigurationManager _configManager;
        private readonly ITaskManager _taskManager;
        private readonly IProviderManager _providerManager;

        public BulsatcomScheduledTask(
            ILogger<BulsatcomScheduledTask> logger,
            IServerConfigurationManager configManager,
            ITaskManager taskManager,
            IProviderManager providerManager)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));
            _providerManager = providerManager ?? throw new ArgumentNullException(nameof(providerManager));
        }

        public string Name => "Generate Bulsatcom Files";
        public string Description => "Generates M3U playlist and EPG files from Bulsatcom IPTV service";
        public string Category => "Live TV";
        public string Key => "BulsatcomFileGeneration";
        public bool IsHidden => false;
        public bool IsEnabled => true;

        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting Bulsatcom file generation task");
            
            try
            {
                progress?.Report(0);
                
                var pluginInstance = Plugin.Instance;
                if (pluginInstance == null)
                {
                    _logger.LogError("Plugin instance is null");
                    return;
                }

                var config = pluginInstance.Configuration;
                if (config == null)
                {
                    _logger.LogError("Plugin configuration is null");
                    return;
                }

                // Basic validation
                if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password))
                {
                    _logger.LogWarning("Username or password not configured");
                    return;
                }

                progress?.Report(20);

                // Create output directory
                var dataPath = pluginInstance.DataFolderPath;
                if (string.IsNullOrEmpty(dataPath))
                {
                    _logger.LogError("Plugin DataFolderPath is not available");
                    return;
                }
                _logger.LogInformation($"Files will be saved to: {dataPath}");
                
                if (!Directory.Exists(dataPath))
                {
                    Directory.CreateDirectory(dataPath);
                    _logger.LogInformation($"Created data directory: {dataPath}");
                }

                // Ensure channel logos are cached locally for persistent offline display
                var logosDir = Path.Combine(dataPath, "logos");
                if (!Directory.Exists(logosDir) || Directory.GetFiles(logosDir, "*.png").Length < 10)
                {
                    await EnsureLogosDownloadedAsync(logosDir, cancellationToken);
                }

                progress?.Report(40);

                // Fetch channels (uses caching internally)
                var channels = await pluginInstance.GetChannelsWithCacheAsync(_logger, cancellationToken);
                
                if (channels == null || channels.Count == 0)
                {
                    _logger.LogWarning("No channels retrieved from Bulsatcom API");
                    return;
                }

                _logger.LogInformation($"Retrieved {channels.Count} channels from Bulsatcom");

                progress?.Report(60);

                // Construct local stream base URL dynamically from Jellyfin network configuration.
                int port = 8096;
                string baseUrlPath = string.Empty;

                try
                {
                    var netConfig = _configManager.GetConfiguration("network");
                    if (netConfig != null)
                    {
                        var portProp = netConfig.GetType().GetProperty("InternalHttpPort");
                        if (portProp?.GetValue(netConfig) is int p && p > 0)
                        {
                            port = p;
                        }

                        var baseProp = netConfig.GetType().GetProperty("BaseUrl");
                        if (baseProp?.GetValue(netConfig) is string b)
                        {
                            baseUrlPath = b;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not resolve dynamic network config, falling back to default port 8096");
                }

                if (!string.IsNullOrEmpty(baseUrlPath) && !baseUrlPath.StartsWith("/"))
                {
                    baseUrlPath = "/" + baseUrlPath;
                }
                var baseUrl = $"http://127.0.0.1:{port}{baseUrlPath}";

                // Generate M3U file
                var m3uPath = Path.Combine(dataPath, config.M3uFileName);
                var m3uContent = new StringBuilder("#EXTM3U\n");
                
                foreach (var channel in channels)
                {
                    if (!string.IsNullOrWhiteSpace(config.BlockedGenres) && 
                        config.BlockedGenres.Split(',').Any(g => g.Trim() == channel.Genre))
                    {
                        continue;
                    }
                    
                    var radioValue = channel.Radio ? "true" : "false";
                    var ratingAttr = channel.IsAdult ? " tvg-rating=\"18\" parental-rating=\"18\"" : " tvg-rating=\"0\" parental-rating=\"0\"";
                    var logoUrl = $"{baseUrl}/Plugins/Bulsatcom/Logos/{channel.EpgName}.png";
                    m3uContent.AppendLine($"#EXTINF:{channel.ChannelId} radio=\"{radioValue}\" group-title=\"{channel.Genre}\" tvg-id=\"{channel.EpgName}\" tvg-name=\"{channel.Title}\" tvg-chno=\"{channel.ChannelId}\" tvg-logo=\"{logoUrl}\"{ratingAttr},{channel.Title}");
                    
                    // Route streams through local redirect endpoint
                    var redirectUrl = $"{baseUrl}/Plugins/Bulsatcom/Stream/{channel.ChannelId}";
                    m3uContent.AppendLine(redirectUrl);
                }
                
                var newM3uContent = m3uContent.ToString();
                bool m3uChanged = true;
                if (File.Exists(m3uPath))
                {
                    var existingM3u = await File.ReadAllTextAsync(m3uPath, cancellationToken);
                    if (string.Equals(existingM3u, newM3uContent, StringComparison.Ordinal))
                    {
                        m3uChanged = false;
                        _logger.LogInformation("M3U playlist content is unchanged. Skipping file write to prevent Live TV tuner reload and PVR client reset.");
                    }
                }

                if (m3uChanged)
                {
                    var tempM3uPath = m3uPath + ".tmp";
                    await File.WriteAllTextAsync(tempM3uPath, newM3uContent, cancellationToken);
                    File.Move(tempM3uPath, m3uPath, overwrite: true);
                    _logger.LogInformation($"Successfully updated M3U file with {channels.Count} channels: {m3uPath}");
                }
                
                progress?.Report(80);

                // Generate EPG XML file
                bool epgChanged = false;
                if (config.DownloadEpg)
                {
                    var epgPath = Path.Combine(dataPath, config.EpgFileName);
                    var targetChannels = channels
                        .Where(c => string.IsNullOrWhiteSpace(config.BlockedGenres) || 
                                    !config.BlockedGenres.Split(',').Any(g => g.Trim() == c.Genre))
                        .ToList();

                    var doc = new XDocument(
                        new XDeclaration("1.0", "utf-8", "yes"),
                        new XElement("tv")
                    );
                    var tvElement = doc.Element("tv")!;

                    // Add channel elements
                    foreach (var channel in targetChannels)
                    {
                        var channelEl = new XElement("channel",
                            new XAttribute("id", channel.EpgName ?? string.Empty),
                            new XElement("display-name", channel.Title ?? string.Empty),
                            new XElement("icon", new XAttribute("src", $"{baseUrl}/Plugins/Bulsatcom/Logos/{channel.EpgName}.png"))
                        );
                        tvElement.Add(channelEl);
                    }

                    bool externalEpgLoaded = false;
                    var externalIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    // Try downloading and merging external EPG
                    if (!string.IsNullOrWhiteSpace(config.EpgSourceUrl))
                    {
                        try
                        {
                            _logger.LogInformation("Downloading EPG from external source: {Url}", config.EpgSourceUrl);
                            using (var httpClient = new HttpClient())
                            {
                                httpClient.Timeout = TimeSpan.FromSeconds(60);
                                var xmlBytes = await httpClient.GetByteArrayAsync(config.EpgSourceUrl, cancellationToken);
                                
                                string xmlContent;
                                if (xmlBytes.Length > 2 && xmlBytes[0] == 0x1F && xmlBytes[1] == 0x8B)
                                {
                                    _logger.LogInformation("Decompressing GZip external EPG data...");
                                    using (var ms = new MemoryStream(xmlBytes))
                                    using (var gzip = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Decompress))
                                    using (var reader = new StreamReader(gzip, Encoding.UTF8))
                                    {
                                        xmlContent = await reader.ReadToEndAsync(cancellationToken);
                                    }
                                }
                                else
                                {
                                    xmlContent = Encoding.UTF8.GetString(xmlBytes);
                                }

                                _logger.LogInformation("Parsing external XMLTV...");
                                var extDoc = XDocument.Parse(xmlContent);
                                var extTv = extDoc.Element("tv");
                                
                                if (extTv != null)
                                {
                                    // Map channel names to bulsat EpgNames
                                    var bulsatNormalMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                    foreach (var c in targetChannels)
                                    {
                                        if (!string.IsNullOrEmpty(c.Title))
                                            bulsatNormalMap[NormalizeName(c.Title)] = c.EpgName ?? string.Empty;
                                        if (!string.IsNullOrEmpty(c.EpgName))
                                            bulsatNormalMap[NormalizeName(c.EpgName)] = c.EpgName ?? string.Empty;
                                    }

                                    foreach (var chEl in extTv.Elements("channel"))
                                    {
                                        var extId = chEl.Attribute("id")?.Value;
                                        if (string.IsNullOrEmpty(extId)) continue;

                                        foreach (var nameEl in chEl.Elements("display-name"))
                                        {
                                            var normalized = NormalizeName(nameEl.Value);
                                            if (bulsatNormalMap.TryGetValue(normalized, out var bulsatEpgName))
                                            {
                                                externalIdMap[extId] = bulsatEpgName;
                                                break;
                                            }
                                        }

                                        if (!externalIdMap.ContainsKey(extId))
                                        {
                                            var normalizedId = NormalizeName(extId);
                                            if (bulsatNormalMap.TryGetValue(normalizedId, out var bulsatEpgName))
                                            {
                                                externalIdMap[extId] = bulsatEpgName;
                                            }
                                        }
                                    }

                                    _logger.LogInformation("Mapped {Count} channels to external EPG source", externalIdMap.Count);

                                    // Copy programmes
                                    int programmeCount = 0;
                                    foreach (var progEl in extTv.Elements("programme"))
                                    {
                                        var extChannelId = progEl.Attribute("channel")?.Value;
                                        if (extChannelId != null && externalIdMap.TryGetValue(extChannelId, out var bulsatEpgName))
                                        {
                                            var newProg = new XElement(progEl);
                                            newProg.SetAttributeValue("channel", bulsatEpgName);
                                            EnhanceProgramCategories(newProg);
                                            tvElement.Add(newProg);
                                            programmeCount++;
                                        }
                                    }

                                    _logger.LogInformation("Added {Count} programme entries from external EPG", programmeCount);
                                    externalEpgLoaded = true;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to load external EPG, falling back to basic API EPG.");
                        }
                    }

                    // Fallback to current show EPG from Bulsatcom API for unmapped/missing channels
                    var channelsWithoutPrograms = targetChannels
                        .Where(c => !externalEpgLoaded || !externalIdMap.ContainsValue(c.EpgName ?? string.Empty))
                        .ToList();

                    if (channelsWithoutPrograms.Count > 0)
                    {
                        _logger.LogInformation("Generating EPG from Bulsatcom API current program info for {Count} channels", channelsWithoutPrograms.Count);
                        int apiProgCount = 0;
                        foreach (var channel in channelsWithoutPrograms)
                        {
                            var programTitle = channel.ProgramTitle;
                            if (string.IsNullOrWhiteSpace(programTitle)) continue;

                            var startFormatted = FormatXmltvDate(channel.EffectiveStart);
                            var stopFormatted = FormatXmltvDate(channel.EffectiveStop);

                            if (string.IsNullOrEmpty(startFormatted))
                            {
                                startFormatted = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss +0000").Replace(":", "");
                            }
                            if (string.IsNullOrEmpty(stopFormatted))
                            {
                                var startDto = DateTimeOffset.UtcNow;
                                stopFormatted = startDto.AddHours(2).ToString("yyyyMMddHHmmss +0000").Replace(":", "");
                            }

                            var progEl = new XElement("programme",
                                new XAttribute("start", startFormatted),
                                new XAttribute("stop", stopFormatted),
                                new XAttribute("channel", channel.EpgName ?? string.Empty),
                                new XElement("title", 
                                    new XAttribute("lang", "bg"),
                                    programTitle
                                )
                            );

                            if (!string.IsNullOrWhiteSpace(channel.Genre))
                            {
                                progEl.Add(new XElement("category",
                                    new XAttribute("lang", "bg"),
                                    channel.Genre
                                ));
                            }

                            var desc = channel.EffectiveDescription;
                            if (!string.IsNullOrWhiteSpace(desc))
                            {
                                progEl.Add(new XElement("desc",
                                    new XAttribute("lang", "bg"),
                                    desc
                                ));
                            }

                            EnhanceProgramCategories(progEl);
                            tvElement.Add(progEl);
                            apiProgCount++;
                        }
                        _logger.LogInformation("Added {Count} current program listings from Bulsatcom API", apiProgCount);
                    }

                    // Enrichment: next programme for single-entry channels, posters on every programme, now/next json.
                    try
                    {
                        if (config.EnablePosters)
                        {
                            pluginInstance.Posters ??= new PosterResolver(_logger, _providerManager, dataPath);
                        }

                        var enricher = new EpgEnricher(_logger, baseUrl, config.EnablePosters ? pluginInstance.Posters : null);
                        // Bulsatcom is the authority for what is on air: cache its now/next and correct the external guide with it.
                        var schedule = pluginInstance.Schedule ??= new ScheduleStore(_logger, dataPath);
                        enricher.IngestCurrent(targetChannels, schedule);
                        await enricher.PollNowNextAsync(targetChannels, pluginInstance.CachedSession, schedule, TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(150), cancellationToken).ConfigureAwait(false);
                        enricher.Reconcile(tvElement, targetChannels, schedule, EnhanceProgramCategories);
                        schedule.Save();

                        if (config.EnablePosters)
                        {
                            var (real, card) = enricher.AddPosterIcons(tvElement, targetChannels.Where(c => c.EpgName != null).ToDictionary(c => c.EpgName!, c => c.Title ?? c.EpgName!, StringComparer.OrdinalIgnoreCase));
                            _logger.LogInformation("Poster icons added: {Real} real posters, {Card} generated cards", real, card);
                        }

                        enricher.WriteNowNext(tvElement, targetChannels, Path.Combine(dataPath, "nownext.json"));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "EPG enrichment failed, the plain EPG is still written");
                    }

                    var settings = new System.Xml.XmlWriterSettings
                    {
                        Indent = true,
                        Encoding = Encoding.UTF8
                    };

                    string newEpgContent;
                    using (var ms = new MemoryStream())
                    {
                        using (var writer = System.Xml.XmlWriter.Create(ms, settings))
                        {
                            doc.Save(writer);
                        }
                        newEpgContent = Encoding.UTF8.GetString(ms.ToArray());
                    }

                    epgChanged = true;
                    if (File.Exists(epgPath))
                    {
                        var currentEpg = await File.ReadAllTextAsync(epgPath, cancellationToken);
                        if (string.Equals(currentEpg, newEpgContent, StringComparison.Ordinal))
                        {
                            epgChanged = false;
                            _logger.LogInformation("EPG XML content is identical to existing file. Skipping file write.");
                        }
                    }

                    if (epgChanged)
                    {
                        var tempEpgPath = epgPath + ".tmp";
                        await File.WriteAllTextAsync(tempEpgPath, newEpgContent, cancellationToken);
                        File.Move(tempEpgPath, epgPath, overwrite: true);
                        _logger.LogInformation("Successfully updated EPG file: {Path}", epgPath);

                        // Invalidate Jellyfin's internal XMLTV cache so it immediately reloads the new guide
                        try
                        {
                            var xmltvCacheDir = Path.Combine(_configManager.ApplicationPaths.CachePath, "xmltv");
                            if (Directory.Exists(xmltvCacheDir))
                            {
                                foreach (var cacheFile in Directory.GetFiles(xmltvCacheDir, "*.xml"))
                                {
                                    try
                                    {
                                        File.Delete(cacheFile);
                                        _logger.LogInformation("Invalidated cached XMLTV file: {Path}", cacheFile);
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogDebug(ex, "Could not delete cached XMLTV file: {Path}", cacheFile);
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Error clearing Jellyfin XMLTV cache directory");
                        }
                    }
                }

                progress?.Report(100);
                _logger.LogInformation($"Bulsatcom file generation task completed. Storage location: {dataPath}");

                // Trigger Refresh Guide task in Jellyfin ONLY if files actually changed
                if (m3uChanged || epgChanged)
                {
                    if (config.EnableAutoGuideRefresh)
                    {
                        try
                        {
                            var refreshTask = _taskManager.ScheduledTasks.FirstOrDefault(t => t.Name == "Refresh Guide");
                            if (refreshTask != null)
                            {
                                _logger.LogInformation("M3U or EPG data changed. Triggering Jellyfin 'Refresh Guide' scheduled task...");
                                _ = Task.Run(() => _taskManager.Execute(refreshTask, new TaskOptions()));
                            }
                            else
                            {
                                _logger.LogWarning("Jellyfin 'Refresh Guide' scheduled task not found.");
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error occurred while triggering Jellyfin 'Refresh Guide' scheduled task.");
                        }
                    }
                }
                else
                {
                    _logger.LogInformation("M3U and EPG are unchanged. Skipping 'Refresh Guide' to ensure active streams and PVR clients are not interrupted.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during Bulsatcom file generation");
                throw;
            }
        }

        private async Task EnsureLogosDownloadedAsync(string logosDir, CancellationToken cancellationToken)
        {
            try
            {
                Directory.CreateDirectory(logosDir);
                var existingLogos = Directory.GetFiles(logosDir, "*.png");
                if (existingLogos.Length >= 260)
                {
                    _logger.LogInformation("Channel logos already present in {Path} ({Count} logos). Skipping download.", logosDir, existingLogos.Length);
                    return;
                }

                _logger.LogInformation("Checking for local Bulsatcom logos package...");

                var versionStr = Plugin.Instance?.Version != null ? $"v{Plugin.Instance.Version}" : "latest";
                var zipUrl = $"https://github.com/HA-HUB-I/Jellyfin-bsc/releases/download/{versionStr}/bulsat_logos.zip";
                using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-Bulsatcom-Plugin");

                using var response = await httpClient.GetAsync(zipUrl, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Logos package not downloaded (HTTP {Status}). Using locally present logos in {Path}", response.StatusCode, logosDir);
                    return;
                }

                var zipBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                using var ms = new MemoryStream(zipBytes);
                using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

                int extracted = 0;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) || !entry.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var destPath = Path.Combine(logosDir, entry.Name);
                    entry.ExtractToFile(destPath, overwrite: true);
                    extracted++;
                }

                _logger.LogInformation("Successfully extracted {Count} channel logos to {Path}", extracted, logosDir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not auto-download logos pack (using locally present logos).");
            }
        }

        private static string FormatXmltvDate(string? dateStr)
        {
            if (string.IsNullOrWhiteSpace(dateStr))
            {
                return string.Empty;
            }

            if (long.TryParse(dateStr, out var unixTime))
            {
                try
                {
                    var dto = DateTimeOffset.FromUnixTimeSeconds(unixTime);
                    return dto.ToString("yyyyMMddHHmmss zzz").Replace(":", "");
                }
                catch
                {
                    // Ignore
                }
            }

            if (DateTime.TryParse(dateStr, out var dt))
            {
                var dto = new DateTimeOffset(dt);
                return dto.ToString("yyyyMMddHHmmss zzz").Replace(":", "");
            }

            return dateStr;
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            
            var translit = TransliterateBulgarian(name);
            
            var sb = new StringBuilder();
            foreach (var c in translit.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                }
            }
            
            var normalized = sb.ToString();
            normalized = normalized
                .Replace("fhd", "")
                .Replace("hd", "")
                .Replace("sd", "")
                .Replace("tv", "")
                .Replace("тв", "")
                .Replace("bg", "")
                .Replace("бг", "");
                
            return normalized;
        }

        private static string TransliterateBulgarian(string text)
        {
            var map = new Dictionary<char, string>
            {
                {'а', "a"}, {'б', "b"}, {'в', "v"}, {'г', "g"}, {'д', "d"},
                {'е', "e"}, {'ж', "zh"}, {'з', "z"}, {'и', "i"}, {'й', "y"},
                {'к', "k"}, {'л', "l"}, {'м', "m"}, {'н', "n"}, {'о', "o"},
                {'п', "p"}, {'р', "r"}, {'с', "s"}, {'т', "t"}, {'у', "u"},
                {'ф', "f"}, {'х', "h"}, {'ц', "ts"}, {'ч', "ch"}, {'ш', "sh"},
                {'щ', "sht"}, {'ъ', "a"}, {'ь', "y"}, {'ю', "yu"}, {'я', "ya"}
            };
            
            var sb = new StringBuilder();
            foreach (var c in text.ToLowerInvariant())
            {
                if (map.TryGetValue(c, out var replacement))
                {
                    sb.Append(replacement);
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static void EnhanceProgramCategories(XElement progEl)
        {
            var categories = progEl.Elements("category").Select(c => c.Value).ToList();
            var title = progEl.Element("title")?.Value ?? string.Empty;
            var fullText = string.Join(" ", categories) + " " + title;

            bool hasCategory(string name) => categories.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));

            // Movie
            if ((fullText.IndexOf("филм", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("movie", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("кино", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Movie"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Movie"));
            }

            // Series
            if ((fullText.IndexOf("сериал", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("series", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("серии", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("епизод", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("сезон", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Series"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Series"));
                if (progEl.Element("episode-num") == null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(title, @"([Сс]езон\s*\d+)?\s*,?\s*([Ее]п\.\s*\d+)");
                    var epText = m.Success ? m.Value.Trim() : "Епизод";
                    progEl.Add(new XElement("episode-num", new XAttribute("system", "onscreen"), epText));
                }
            }

            // Sports
            if ((fullText.IndexOf("спорт", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("sport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("мач", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("футбол", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("formula", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("лига", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Sports"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Sports"));
            }

            // News
            if ((fullText.IndexOf("новини", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("news", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("емисия", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("информацион", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("News"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "News"));
            }

            // Kids
            if ((fullText.IndexOf("детско", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("kids", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("анимаци", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("children", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("cartoon", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Kids"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Kids"));
            }

            // Documentary
            if ((fullText.IndexOf("научно", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("документ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("documentary", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Documentary"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Documentary"));
            }

            // Music
            if ((fullText.IndexOf("музик", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 fullText.IndexOf("music", StringComparison.OrdinalIgnoreCase) >= 0) && !hasCategory("Music"))
            {
                progEl.Add(new XElement("category", new XAttribute("lang", "en"), "Music"));
            }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // Run every 12 hours by default
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.IntervalTrigger,
                    IntervalTicks = TimeSpan.FromHours(12).Ticks
                }
            };
        }
    }

    /// <summary>
    /// Background task that looks up real posters for the programme titles in the generated EPG.
    /// It is throttled and time-boxed, pauses while someone is watching, and only regenerates the EPG
    /// (which refreshes the guide) once enough new posters were found.
    /// </summary>
    public class BulsatcomPosterTask : IScheduledTask
    {
        private readonly ILogger<BulsatcomPosterTask> _logger;
        private readonly IProviderManager _providerManager;
        private readonly ISessionManager _sessionManager;
        private readonly ITaskManager _taskManager;

        public BulsatcomPosterTask(
            ILogger<BulsatcomPosterTask> logger,
            IProviderManager providerManager,
            ISessionManager sessionManager,
            ITaskManager taskManager)
        {
            _logger = logger;
            _providerManager = providerManager;
            _sessionManager = sessionManager;
            _taskManager = taskManager;
        }

        public string Name => "Find Bulsatcom EPG posters";
        public string Description => "Looks up posters for programme titles (TMDb/Jellyfin providers, TVmaze, Wikipedia) and caches them";
        public string Category => "Live TV";
        public string Key => "BulsatcomPosterLookup";

        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var plugin = Plugin.Instance;
            var config = plugin?.Configuration;
            if (plugin == null || config == null || !config.EnablePosters)
            {
                return;
            }

            var dataPath = plugin.DataFolderPath;
            var epgPath = Path.Combine(dataPath, config.EpgFileName);
            if (!File.Exists(epgPath))
            {
                _logger.LogInformation("EPG file not generated yet, skipping poster lookup");
                return;
            }

            plugin.Posters ??= new PosterResolver(_logger, _providerManager, dataPath);
            var resolver = plugin.Posters;

            XDocument doc;
            try
            {
                doc = XDocument.Load(epgPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read EPG file for poster lookup");
                return;
            }

            // Soonest-airing titles first, so the visible part of the guide gets posters before next week's.
            var pending = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            var nowUtc = DateTimeOffset.UtcNow;
            var upcoming = (doc.Root?.Elements("programme") ?? Enumerable.Empty<XElement>())
                .Select(p => new
                {
                    El = p,
                    Ok = EpgEnricher.TryParseXmltvTime((string?)p.Attribute("start"), out var st) & EpgEnricher.TryParseXmltvTime((string?)p.Attribute("stop"), out var en),
                    Start = EpgEnricher.TryParseXmltvTime((string?)p.Attribute("start"), out var st2) ? st2 : DateTimeOffset.MaxValue,
                    Stop = EpgEnricher.TryParseXmltvTime((string?)p.Attribute("stop"), out var en2) ? en2 : DateTimeOffset.MinValue
                })
                .Where(x => x.Ok && x.Stop > nowUtc)
                .OrderBy(x => x.Start)
                .Select(x => x.El);
            foreach (var prog in upcoming)
            {
                var title = prog.Element("title")?.Value;
                var cats = prog.Elements("category").Select(c => c.Value).ToList();
                if (!PosterResolver.IsEligible(title, cats))
                {
                    continue;
                }

                var key = PosterResolver.Key(title);
                if (seen.Add(key) && resolver.NeedsLookup(key))
                {
                    pending.Add(new KeyValuePair<string, string>(key, title!));
                }
            }

            _logger.LogInformation("Poster lookup: {Pending} titles need a lookup", pending.Count);
            progress?.Report(10);

            int hits = 0, done = 0;
            if (pending.Count > 0)
            {
                var budget = TimeSpan.FromMinutes(Math.Clamp(config.PosterBudgetMinutes, 1, 60));
                (hits, done) = await resolver.ResolveBatchAsync(
                    pending,
                    budget,
                    () => config.PausePosterLookupDuringPlayback && _sessionManager.Sessions.Any(s => s.NowPlayingItem != null),
                    cancellationToken).ConfigureAwait(false);
            }

            TrimCardCache(Path.Combine(dataPath, "poster_cards"), config.PosterCardCacheMaxMb);
            progress?.Report(90);

            if (hits >= 10 || (hits > 0 && pending.Count - done <= 60))
            {
                _logger.LogInformation("{Hits} new posters found, regenerating the EPG", hits);
                try
                {
                    _taskManager.QueueScheduledTask<BulsatcomScheduledTask>();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not queue EPG regeneration");
                }
            }

            // More titles waiting: continue right away instead of waiting for the next 30 minute trigger.
            if (done > 0 && pending.Count - done > 0 && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    _taskManager.QueueScheduledTask<BulsatcomPosterTask>();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not queue the next poster lookup batch");
                }
            }

            progress?.Report(100);
        }

        private void TrimCardCache(string dir, int maxMb)
        {
            try
            {
                if (!Directory.Exists(dir))
                {
                    return;
                }

                var files = new DirectoryInfo(dir).GetFiles("*.png").OrderBy(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc).ToList();
                var total = files.Sum(f => f.Length);
                var limit = (long)Math.Max(10, maxMb) * 1024 * 1024;
                if (total <= limit)
                {
                    return;
                }

                var target = limit * 8 / 10;
                var removed = 0;
                foreach (var f in files)
                {
                    if (total <= target)
                    {
                        break;
                    }

                    total -= f.Length;
                    f.Delete();
                    removed++;
                }

                _logger.LogInformation("Poster card cache trimmed: removed {Count} files", removed);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Poster card cache trim failed");
            }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.IntervalTrigger,
                    IntervalTicks = TimeSpan.FromMinutes(30).Ticks
                }
            };
        }
    }

    /// <summary>
    /// Hourly snapshot of what Bulsatcom says is on air now and next, kept in a local cache. When something
    /// changed it regenerates the EPG so the guide never drifts from the real broadcast.
    /// </summary>
    public class BulsatcomSchedulePollTask : IScheduledTask
    {
        private readonly ILogger<BulsatcomSchedulePollTask> _logger;
        private readonly ITaskManager _taskManager;

        public BulsatcomSchedulePollTask(ILogger<BulsatcomSchedulePollTask> logger, ITaskManager taskManager)
        {
            _logger = logger;
            _taskManager = taskManager;
        }

        public string Name => "Snapshot Bulsatcom now/next";
        public string Description => "Caches the current and next programme Bulsatcom reports for every channel and keeps the EPG in line with it";
        public string Category => "Live TV";
        public string Key => "BulsatcomSchedulePoll";

        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var plugin = Plugin.Instance;
            var config = plugin?.Configuration;
            if (plugin == null || config == null || string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password))
            {
                return;
            }

            var channels = await plugin.GetChannelsWithCacheAsync(_logger, cancellationToken, TimeSpan.FromMinutes(5), false).ConfigureAwait(false);
            if (channels.Count == 0)
            {
                return;
            }

            progress?.Report(20);
            var schedule = plugin.Schedule ??= new ScheduleStore(_logger, plugin.DataFolderPath);
            var enricher = new EpgEnricher(_logger, string.Empty, null);
            var changed = enricher.IngestCurrent(channels, schedule);
            changed += await enricher.PollNowNextAsync(channels, plugin.CachedSession, schedule, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(4), cancellationToken).ConfigureAwait(false);
            schedule.Save();
            progress?.Report(90);

            if (changed > 0 && config.DownloadEpg)
            {
                try
                {
                    _taskManager.QueueScheduledTask<BulsatcomScheduledTask>();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not queue EPG regeneration");
                }
            }

            progress?.Report(100);
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.IntervalTrigger,
                    IntervalTicks = TimeSpan.FromHours(1).Ticks
                }
            };
        }
    }
}
