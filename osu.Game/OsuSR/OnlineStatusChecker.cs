// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Database;

namespace osu.Game.OsuSR
{
    /// <summary>
    /// The user's own osu! OAuth application (API v2, "client credentials"). Kept in <c>osu-sr/online-credentials.json</c>
    /// in the game's data folder, never in the repository.
    /// </summary>
    public class OnlineCredentials
    {
        private const string directory = "osu-sr";
        private const string file = "online-credentials.json";

        public string ClientId { get; set; } = string.Empty;
        public string ClientSecret { get; set; } = string.Empty;

        [JsonIgnore]
        public bool IsSet => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

        public static OnlineCredentials Load(Storage storage)
        {
            try
            {
                storage = storage.GetStorageForDirectory(directory);

                if (!storage.Exists(file))
                    return new OnlineCredentials();

                using var stream = storage.GetStream(file);
                using var reader = new System.IO.StreamReader(stream);
                return JsonConvert.DeserializeObject<OnlineCredentials>(reader.ReadToEnd()) ?? new OnlineCredentials();
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the online credentials ({ex.Message})");
                return new OnlineCredentials();
            }
        }

        public void Save(Storage storage)
        {
            try
            {
                storage = storage.GetStorageForDirectory(directory);

                using var output = storage.CreateFileSafely(file);
                using var writer = new System.IO.StreamWriter(output);
                writer.Write(JsonConvert.SerializeObject(this, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not save the online credentials ({ex.Message})");
            }
        }
    }

    /// <summary>
    /// Finds out which local maps are ranked / approved / loved with the public osu! API v2, using the user's own OAuth application
    /// (never the game's official client, and nothing is ever submitted). Maps are asked 50 at a time (<c>GET /beatmaps?ids[]=...</c>)
    /// at a pace below the 60 requests per minute limit, and answers are kept in <c>osu-sr/online-status.json</c>
    /// so only maps not checked yet are asked about next time. The status is written to the local beatmap, which is what the session filters on.
    /// </summary>
    public class OnlineStatusChecker
    {
        public const int BATCH_SIZE = 50;

        /// <summary>One request a bit slower than every second: under the 60 per minute limit.</summary>
        private static readonly TimeSpan request_interval = TimeSpan.FromMilliseconds(1100);

        /// <summary>A map that is not ranked yet (pending, graveyard...) can change, so it is asked about again after this long.</summary>
        private static readonly TimeSpan recheck_after = TimeSpan.FromDays(14);

        private const string directory = "osu-sr";
        private const string cache_file = "online-status.json";

        private const string token_url = "https://osu.ppy.sh/oauth/token";
        private const string beatmaps_url = "https://osu.ppy.sh/api/v2/beatmaps";

        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private readonly Storage storage;
        private readonly RealmAccess realm;

        public OnlineStatusChecker(Storage storage, RealmAccess realm)
        {
            this.storage = storage.GetStorageForDirectory(directory);
            this.realm = realm;
        }

        public class Entry
        {
            public BeatmapOnlineStatus Status { get; set; }
            public DateTimeOffset CheckedAt { get; set; }
        }

        public class Result
        {
            /// <summary>Maps that have an online id and were looked at.</summary>
            public int Total;

            /// <summary>Maps asked about the server this time (the others were answered from the cache).</summary>
            public int Asked;

            public int Ranked;
            public int NotRanked;

            /// <summary>The server did not know these ids (deleted, or not an official map).</summary>
            public int Unknown;

            /// <summary>Maps without an online id, which cannot be checked.</summary>
            public int WithoutId;
        }

        public static bool IsRankedLike(BeatmapOnlineStatus status) => status == BeatmapOnlineStatus.Ranked || status == BeatmapOnlineStatus.Approved || status == BeatmapOnlineStatus.Loved;

        public static BeatmapOnlineStatus? ParseStatus(string? status) => status?.ToLowerInvariant() switch
        {
            "graveyard" => BeatmapOnlineStatus.Graveyard,
            "wip" => BeatmapOnlineStatus.WIP,
            "pending" => BeatmapOnlineStatus.Pending,
            "ranked" => BeatmapOnlineStatus.Ranked,
            "approved" => BeatmapOnlineStatus.Approved,
            "qualified" => BeatmapOnlineStatus.Qualified,
            "loved" => BeatmapOnlineStatus.Loved,
            _ => null
        };

        /// <summary>Checks every local osu! map that has an online id and puts its status on the local beatmap.</summary>
        /// <param name="credentials">The user's OAuth application.</param>
        /// <param name="progress">Told in words (French, for the screen) where it is.</param>
        /// <param name="cancellationToken">Stops the check.</param>
        public async Task<Result> RunAsync(OnlineCredentials credentials, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            var cache = loadCache();
            var result = new Result();

            var maps = realm.Run(r => r.All<BeatmapInfo>().AsEnumerable()
                                       .Where(b => b.Ruleset.ShortName == "osu" && !b.Hidden)
                                       .Select(b => (b.ID, b.OnlineID, b.Status))
                                       .ToList());

            result.WithoutId = maps.Count(m => m.OnlineID <= 0);
            var withId = maps.Where(m => m.OnlineID > 0).ToList();
            result.Total = withId.Count;

            var now = DateTimeOffset.UtcNow;
            bool isFresh(int id) => cache.TryGetValue(id, out var e) && (IsRankedLike(e.Status) || now - e.CheckedAt < recheck_after);

            var toAsk = withId.Select(m => m.OnlineID).Distinct().Where(id => !isFresh(id)).ToList();
            result.Asked = toAsk.Count;

            if (toAsk.Count > 0)
            {
                progress?.Report("Connexion à l'API osu!...");
                string token = await getTokenAsync(credentials, cancellationToken).ConfigureAwait(false);

                int batches = (toAsk.Count + BATCH_SIZE - 1) / BATCH_SIZE;
                int done = 0;

                foreach (int[] batch in toAsk.Chunk(BATCH_SIZE))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report($"Vérification du statut des maps : requête {done + 1}/{batches}");

                    var started = DateTime.UtcNow;
                    Dictionary<int, BeatmapOnlineStatus> answer = await getStatusesAsync(token, batch, cancellationToken).ConfigureAwait(false);

                    foreach (int id in batch)
                    {
                        // Not in the answer: the server does not know this map. Remember it as such so it is not asked about at every check.
                        cache[id] = new Entry { Status = answer.TryGetValue(id, out var s) ? s : BeatmapOnlineStatus.None, CheckedAt = now };
                    }

                    saveCache(cache);
                    done++;

                    var wait = request_interval - (DateTime.UtcNow - started);

                    if (wait > TimeSpan.Zero && done < batches)
                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }

            progress?.Report("Mise à jour des maps...");
            apply(withId, cache, result);

            return result;
        }

        private void apply(List<(Guid ID, int OnlineID, BeatmapOnlineStatus Status)> maps, Dictionary<int, Entry> cache, Result result)
        {
            var changes = new List<(Guid ID, BeatmapOnlineStatus Status)>();

            foreach (var m in maps)
            {
                if (!cache.TryGetValue(m.OnlineID, out var entry) || entry.Status == BeatmapOnlineStatus.None)
                {
                    result.Unknown++;
                    continue;
                }

                if (IsRankedLike(entry.Status))
                    result.Ranked++;
                else
                    result.NotRanked++;

                if (m.Status != entry.Status && m.Status != BeatmapOnlineStatus.LocallyModified)
                    changes.Add((m.ID, entry.Status));
            }

            if (changes.Count == 0)
                return;

            realm.Write(r =>
            {
                foreach (var (id, status) in changes)
                {
                    var beatmap = r.Find<BeatmapInfo>(id);

                    if (beatmap != null)
                        beatmap.Status = status;
                }
            });
        }

        private static async Task<string> getTokenAsync(OnlineCredentials credentials, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, token_url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = credentials.ClientId.Trim(),
                    ["client_secret"] = credentials.ClientSecret.Trim(),
                    ["grant_type"] = "client_credentials",
                    ["scope"] = "public",
                })
            };

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.BadRequest)
                throw new InvalidOperationException("Client ID ou Client Secret refusé par osu! (vérifie-les dans les réglages OAuth de ton compte).");

            response.EnsureSuccessStatusCode();

            var json = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return json.Value<string>("access_token") ?? throw new InvalidOperationException("Réponse inattendue du serveur osu!.");
        }

        private static async Task<Dictionary<int, BeatmapOnlineStatus>> getStatusesAsync(string token, int[] ids, CancellationToken cancellationToken)
        {
            string url = beatmaps_url + "?" + string.Join("&", ids.Select(id => $"ids[]={id}"));

            // Too many requests: wait for the limit to pass, a few times, then give up.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.ParseAdd("application/json");

                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == (HttpStatusCode)429)
                {
                    Logger.Log("OSU SR: osu! API rate limit reached, waiting a minute");
                    await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var json = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                var statuses = new Dictionary<int, BeatmapOnlineStatus>();

                foreach (var beatmap in json["beatmaps"] ?? new JArray())
                {
                    if (beatmap.Type != JTokenType.Object) continue;

                    int id = beatmap.Value<int?>("id") ?? 0;

                    if (id > 0 && ParseStatus(beatmap.Value<string>("status")) is BeatmapOnlineStatus status)
                        statuses[id] = status;
                }

                return statuses;
            }

            throw new InvalidOperationException("Limite de requêtes osu! atteinte, réessaie dans quelques minutes.");
        }

        private Dictionary<int, Entry> loadCache()
        {
            try
            {
                if (!storage.Exists(cache_file))
                    return new Dictionary<int, Entry>();

                using var stream = storage.GetStream(cache_file);
                using var reader = new System.IO.StreamReader(stream);
                return JsonConvert.DeserializeObject<Dictionary<int, Entry>>(reader.ReadToEnd()) ?? new Dictionary<int, Entry>();
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not read the online status cache ({ex.Message})");
                return new Dictionary<int, Entry>();
            }
        }

        private void saveCache(Dictionary<int, Entry> cache)
        {
            try
            {
                using var output = storage.CreateFileSafely(cache_file);
                using var writer = new System.IO.StreamWriter(output);
                writer.Write(JsonConvert.SerializeObject(cache));
            }
            catch (Exception ex)
            {
                Logger.Log($"OSU SR: could not save the online status cache ({ex.Message})");
            }
        }
    }
}
