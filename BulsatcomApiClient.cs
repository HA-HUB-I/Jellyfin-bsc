using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BulsatcomChannel
{
    /// <summary>
    /// API client for Bulsatcom IPTV service
    /// </summary>
    public class BulsatcomApiClient
    {
        private readonly ILogger _logger;
        private readonly HttpClient _httpClient;
        private const string ApiUrl = "https://api.iptv.bulsat.com";
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/61.0.3163.100 Safari/537.36";
        
        private readonly string[] _osTypes = { "pcweb", "samsungtv" };
        
        public BulsatcomApiClient(ILogger logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            
            _httpClient.DefaultRequestHeaders.Add("User-Agent", UserAgent);
            _httpClient.DefaultRequestHeaders.Add("Accept", "*/*");
            _httpClient.DefaultRequestHeaders.Add("Accept-Language", "bg-BG,bg;q=0.8,en;q=0.6");
            _httpClient.DefaultRequestHeaders.Add("Origin", "https://test.iptv.bulsat.com");
            _httpClient.DefaultRequestHeaders.Add("Referer", "https://test.iptv.bulsat.com/iptv-login.php");
        }

        /// <summary>
        /// Authenticate with Bulsatcom API
        /// </summary>
        public async Task<string> LoginAsync(string username, string password, int osType, CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation($"Attempting login for user: {username}");
                
                var authUrl = osType == 0 ? $"{ApiUrl}/auth" : $"{ApiUrl}/?auth";
                
                // First request to get challenge and session
                var response = await _httpClient.PostAsync(authUrl, null, cancellationToken);
                
                if (!response.Headers.TryGetValues("challenge", out var challengeValues) ||
                    !response.Headers.TryGetValues("ssbulsatapi", out var sessionValues))
                {
                    throw new Exception("Missing authentication headers");
                }

                var challenge = challengeValues.First();
                var session = sessionValues.First();
                
                _logger.LogDebug($"Got challenge: {challenge}, session: {session}");
                
                // Check if already logged in
                if (response.Headers.TryGetValues("logged", out var loggedValues) && 
                    loggedValues.First() == "true")
                {
                    _logger.LogInformation("Already logged in");
                    return session;
                }

                // Encrypt password with AES ECB
                var encryptedPassword = EncryptPassword(password, challenge);
                
                // Second request with credentials
                _httpClient.DefaultRequestHeaders.Remove("SSBULSATAPI");
                _httpClient.DefaultRequestHeaders.Add("SSBULSATAPI", session);
                
                var formData = new Dictionary<string, string>
                {
                    { "user", username },
                    { "device_id", _osTypes[osType] },
                    { "device_name", _osTypes[osType] },
                    { "os_version", _osTypes[osType] },
                    { "os_type", _osTypes[osType] },
                    { "app_version", "0.01" },
                    { "pass", encryptedPassword }
                };

                var content = new FormUrlEncodedContent(formData);
                response = await _httpClient.PostAsync(authUrl, content, cancellationToken);

                if (!response.Headers.TryGetValues("logged", out var loginResult) || 
                    loginResult.First() != "true")
                {
                    _logger.LogError($"Login failed for user: {username}");
                    throw new UnauthorizedAccessException("Invalid Bulsatcom credentials");
                }

                _logger.LogInformation($"Successfully logged in as: {username}");
                return session;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Login error for user {username}: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Get list of live TV channels
        /// </summary>
        public async Task<List<BulsatcomChannel>> GetChannelsAsync(string session, int osType, CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation("Fetching channels list");
                
                var channelsUrl = $"{ApiUrl}/tv/{_osTypes[osType]}/live";
                
                _httpClient.DefaultRequestHeaders.Remove("SSBULSATAPI");
                _httpClient.DefaultRequestHeaders.Add("SSBULSATAPI", session);
                _httpClient.DefaultRequestHeaders.Remove("Access-Control-Request-Method");
                _httpClient.DefaultRequestHeaders.Add("Access-Control-Request-Method", "POST");
                _httpClient.DefaultRequestHeaders.Remove("Access-Control-Request-Headers");
                _httpClient.DefaultRequestHeaders.Add("Access-Control-Request-Headers", "ssbulsatapi");
                
                // OPTIONS request
                await _httpClient.SendAsync(new HttpRequestMessage(HttpMethod.Options, channelsUrl), cancellationToken);
                
                // POST request
                var response = await _httpClient.PostAsync(channelsUrl, null, cancellationToken);
                
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError($"Failed to get channels: {response.StatusCode}");
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                        response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        throw new UnauthorizedAccessException($"Bulsatcom session expired or unauthorized (HTTP {(int)response.StatusCode})");
                    }
                    throw new HttpRequestException($"Bulsatcom API returned error status: {response.StatusCode}");
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var channels = JsonSerializer.Deserialize<List<BulsatcomChannel>>(json) ?? new List<BulsatcomChannel>();
                
                _logger.LogInformation($"Successfully fetched {channels.Count} channels");
                return channels;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error getting channels: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Gets the current and next programme of one channel (POST /epg/short, epg=nownext).
        /// Returns an empty list when the channel is unknown or the endpoint refuses the request.
        /// </summary>
        public async Task<List<BulsatcomNowNextProgramme>> GetNowNextAsync(string session, string epgName, CancellationToken cancellationToken)
        {
            var result = new List<BulsatcomNowNextProgramme>();
            if (string.IsNullOrWhiteSpace(epgName))
            {
                return result;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/epg/short")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    { "epg", "nownext" },
                    { "channel", epgName }
                })
            };
            request.Headers.TryAddWithoutValidation("SSBULSATAPI", session);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException("Bulsatcom session expired or unauthorized (epg/short)");
            }

            if (!response.IsSuccessStatusCode)
            {
                return result;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (doc.RootElement.TryGetProperty("login_error", out _))
            {
                throw new UnauthorizedAccessException("Bulsatcom session rejected (epg/short login_error)");
            }

            if (!doc.RootElement.TryGetProperty(epgName, out var channelEl) ||
                channelEl.ValueKind != JsonValueKind.Object ||
                !channelEl.TryGetProperty("programme", out var progsEl) ||
                progsEl.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var p in progsEl.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var prog = new BulsatcomNowNextProgramme
                {
                    Title = GetString(p, "title"),
                    Description = GetString(p, "desc"),
                    LongDescription = GetString(p, "long_desc"),
                    Start = GetString(p, "start"),
                    Stop = GetString(p, "stop"),
                    Image = GetString(p, "image"),
                    Season = GetInt(p, "season"),
                    Episode = GetInt(p, "episode")
                };

                if (p.TryGetProperty("category", out var catEl) && catEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in catEl.EnumerateArray())
                    {
                        if (c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                        {
                            prog.Categories.Add(c.GetString()!);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(prog.Title))
                {
                    result.Add(prog);
                }
            }

            return result;
        }

        private static string? GetString(JsonElement el, string name)
        {
            return el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        private static int? GetInt(JsonElement el, string name)
        {
            return el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i > 0 ? i : null;
        }

        /// <summary>
        /// Encrypt password using AES ECB mode
        /// </summary>
        private string EncryptPassword(string password, string key)
        {
            // Pad password to 16 bytes
            var paddedPassword = password + new string('\0', 16 - (password.Length % 16));
            var passwordBytes = Encoding.UTF8.GetBytes(paddedPassword);
            var keyBytes = Encoding.UTF8.GetBytes(key);

            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = keyBytes;

                using (var encryptor = aes.CreateEncryptor())
                {
                    var encrypted = encryptor.TransformFinalBlock(passwordBytes, 0, passwordBytes.Length);
                    return Convert.ToBase64String(encrypted);
                }
            }
        }
    }

    /// <summary>
    /// Represents current program information for a Bulsatcom channel
    /// </summary>
    public class BulsatcomProgram
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("desc")]
        public string? Description { get; set; }

        [JsonPropertyName("start")]
        public string? Start { get; set; }

        [JsonPropertyName("stop")]
        public string? Stop { get; set; }

        [JsonPropertyName("startts")]
        public long? StartTs { get; set; }

        [JsonPropertyName("stopts")]
        public long? StopTs { get; set; }
    }

    /// <summary>
    /// A programme returned by the Bulsatcom /epg/short (nownext) endpoint.
    /// </summary>
    public class BulsatcomNowNextProgramme
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? Start { get; set; }
        public string? Stop { get; set; }
        public string? Image { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public List<string> Categories { get; } = new List<string>();
    }

    /// <summary>
    /// Flexible JSON converter for BulsatcomProgram supporting object, string, or null
    /// </summary>
    public class BulsatcomProgramJsonConverter : JsonConverter<BulsatcomProgram>
    {
        public override BulsatcomProgram? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                var title = reader.GetString();
                return string.IsNullOrWhiteSpace(title) ? null : new BulsatcomProgram { Title = title };
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                var root = doc.RootElement;
                var prog = new BulsatcomProgram();
                if (root.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                {
                    prog.Title = titleProp.GetString();
                }
                if (root.TryGetProperty("desc", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                {
                    prog.Description = descProp.GetString();
                }
                if (root.TryGetProperty("start", out var startProp) && startProp.ValueKind == JsonValueKind.String)
                {
                    prog.Start = startProp.GetString();
                }
                if (root.TryGetProperty("stop", out var stopProp) && stopProp.ValueKind == JsonValueKind.String)
                {
                    prog.Stop = stopProp.GetString();
                }
                if (root.TryGetProperty("startts", out var startTsProp) && startTsProp.TryGetInt64(out var startts))
                {
                    prog.StartTs = startts;
                }
                if (root.TryGetProperty("stopts", out var stopTsProp) && stopTsProp.TryGetInt64(out var stopts))
                {
                    prog.StopTs = stopts;
                }
                return prog;
            }

            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, BulsatcomProgram value, JsonSerializerOptions options)
        {
            JsonSerializer.Serialize(writer, value, options);
        }
    }

    /// <summary>
    /// Represents a Bulsatcom TV channel
    /// </summary>
    public class BulsatcomChannel
    {
        [JsonPropertyName("channel")]
        public string? ChannelId { get; set; }
        
        [JsonPropertyName("title")]
        public string? Title { get; set; }
        
        [JsonPropertyName("epg_name")]
        public string? EpgName { get; set; }
        
        [JsonPropertyName("sources")]
        public string? Sources { get; set; }
        
        [JsonPropertyName("radio")]
        public bool Radio { get; set; }
        
        [JsonPropertyName("genre")]
        public string? Genre { get; set; }

        [JsonPropertyName("program")]
        [JsonConverter(typeof(BulsatcomProgramJsonConverter))]
        public BulsatcomProgram? Program { get; set; }

        [JsonPropertyName("desc")]
        public string? Description { get; set; }

        [JsonPropertyName("start")]
        public string? Start { get; set; }

        [JsonPropertyName("stop")]
        public string? Stop { get; set; }

        [JsonPropertyName("pg")]
        public string? Pg { get; set; }

        [JsonIgnore]
        public bool IsAdult => string.Equals(Pg, "PG18", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public string ParentalRating => IsAdult ? "18" : "0";

        [JsonIgnore]
        public string? ProgramTitle => Program?.Title;

        [JsonIgnore]
        public string? EffectiveDescription => !string.IsNullOrWhiteSpace(Description) ? Description : Program?.Description;

        [JsonIgnore]
        public string? EffectiveStart => !string.IsNullOrWhiteSpace(Start) ? Start : Program?.Start;

        [JsonIgnore]
        public string? EffectiveStop => !string.IsNullOrWhiteSpace(Stop) ? Stop : Program?.Stop;
    }
}
