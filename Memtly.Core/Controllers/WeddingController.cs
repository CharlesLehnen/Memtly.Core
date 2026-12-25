using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Memtly.Core.Constants;
using Memtly.Core.Enums;
using Memtly.Core.Extensions;
using Memtly.Core.Helpers;
using Memtly.Core.Helpers.Database;
using Memtly.Core.Models.Database;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Memtly.Core.Controllers
{
    /// <summary>
    /// Wedding additions: guests sign in with just a name (a silent Basic account, so likes,
    /// comments and delete-own work through Memtly's normal permission checks), an
    /// Instagram-style post view, and the photo challenges with a leaderboard.
    /// </summary>
    [AllowAnonymous]
    public class WeddingController : BaseController
    {
        // Guest usernames are "<name> ~<code>"; the code keeps two guests called "Mike" apart.
        public const string GuestMarker = " ~";

        private static readonly SemaphoreSlim ChallengeLock = new SemaphoreSlim(1, 1);

        private readonly ISettingsHelper _settings;
        private readonly IDatabaseHelper _database;
        private readonly IIdentityHelper _identity;
        private readonly IEncryptionHelper _encryption;
        private readonly IFileHelper _fileHelper;
        private readonly ILogger _logger;

        private readonly string RootDirectory;
        private readonly string UploadsDirectory;
        private readonly string ThumbnailsDirectory;
        private readonly string ChallengesFile;

        public WeddingController(ISettingsHelper settings, IDatabaseHelper database, IIdentityHelper identity, IEncryptionHelper encryption, IFileHelper fileHelper, ILogger<WeddingController> logger)
            : base()
        {
            _settings = settings;
            _database = database;
            _identity = identity;
            _encryption = encryption;
            _fileHelper = fileHelper;
            _logger = logger;

            RootDirectory = Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!;
            UploadsDirectory = Path.Combine(RootDirectory, Directories.Public.Uploads);
            ThumbnailsDirectory = Path.Combine(RootDirectory, Directories.Public.Thumbnails);
            ChallengesFile = Path.Combine(RootDirectory, Directories.Private.Config, "wedding-challenges.json");
        }

        /// <summary>The name to show for a username: guest suffixes are dropped.</summary>
        public static string DisplayName(string? username)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                return "A guest";
            }

            var i = username.IndexOf(GuestMarker, StringComparison.Ordinal);
            return i > 0 ? username.Substring(0, i) : username;
        }

        private static readonly string[] CoupleNames = { "charles", "charlie", "jilla", "jilly" };
        private static readonly string[] CoupleSurnames = { "lehnen", "nadimi" };

        /// <summary>"Charlie", "Jilla Nadimi", "charles lehnen"... but not "Charlie Smith" or "Charlie B".</summary>
        public static bool IsReservedName(string name)
        {
            var words = System.Text.RegularExpressions.Regex.Split(name.ToLowerInvariant(), @"[^\p{L}]+").Where(w => w.Length > 0).ToArray();
            return words.Length > 0 && CoupleNames.Contains(words[0]) && words.Skip(1).All(w => CoupleSurnames.Contains(w));
        }

        public static bool IsGuestUsername(string? username)
        {
            return !string.IsNullOrWhiteSpace(username) && username.Contains(GuestMarker, StringComparison.Ordinal);
        }

        // ---------------------------------------------------------------- guests

        [HttpPost]
        public async Task<IActionResult> Join(string name)
        {
            try
            {
                name = (name ?? string.Empty).Trim();
                if (name.Length == 0 || name.Length > 40 || HtmlSanitizer.MayContainXss(name) || name.Contains('~'))
                {
                    return Json(new { success = false, message = "Please type your name." });
                }

                name = HtmlSanitizer.Sanitize(name).Trim();

                // Jilla and Charlie's own names are kept for them (they sign in as admin).
                var isStaff = _identity.IsValid(User) && !IsGuestUsername(User.Identity?.Name);
                if (!isStaff && IsReservedName(name))
                {
                    return Json(new { success = false, reserved = true, message = "That name is saved for the bride and groom. Please add your last name or a nickname." });
                }

                HttpContext.Session.SetString(SessionKey.Viewer.Identity, name);
                HttpContext.Session.SetString(SessionKey.Viewer.EmailAddress, string.Empty);

                // The admin keeps their own account; only the upload name changes.
                if (_identity.IsValid(User) && !IsGuestUsername(User.Identity?.Name))
                {
                    return Json(new { success = true, name });
                }

                UserModel? user = null;
                if (_identity.IsValid(User))
                {
                    user = await _database.GetUser(_identity.GetUserId(User));
                }

                if (user != null)
                {
                    var code = user.Username.Substring(user.Username.IndexOf(GuestMarker, StringComparison.Ordinal) + GuestMarker.Length);
                    if (!DisplayName(user.Username).Equals(name, StringComparison.Ordinal))
                    {
                        user.Username = $"{name}{GuestMarker}{code}";
                        user.Firstname = name;
                        user = await _database.EditUser(user) ?? user;
                    }
                }
                else
                {
                    var code = RandomNumberGenerator.GetHexString(6, true);
                    var username = $"{name}{GuestMarker}{code}";
                    user = await _database.AddUser(new UserModel()
                    {
                        Username = username,
                        Firstname = name,
                        Email = $"{code}@guest.invalid",
                        Password = _encryption.Encrypt(RandomNumberGenerator.GetHexString(32), username.ToLower()),
                        State = AccountState.Active,
                        Level = UserLevel.Basic,
                        Tier = PaidTier.None
                    });
                }

                if (user == null || user.Id <= 0)
                {
                    return Json(new { success = false, message = "Something went wrong. Please try again." });
                }

                await SignIn(user);
                return Json(new { success = true, name });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding guest join failed for '{name}' - {ex?.Message}");
            }

            return Json(new { success = false, message = "Something went wrong. Please try again." });
        }

        private async Task SignIn(UserModel user)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Sid, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.Username.ToLower()),
                new Claim(ClaimTypes.Role, $"{UserLevel.Basic}|{PaidTier.None}"),
            };

            var timeoutMins = await _settings.GetOrDefault(MemtlyConfiguration.Security.Sessions.TimeoutMins, 1440);
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(timeoutMins)
            });
        }

        // ---------------------------------------------------------------- posts

        [HttpGet]
        public async Task<IActionResult> Post(int id)
        {
            try
            {
                var item = await _database.GetGalleryItem(id);
                if (item == null || item.State != GalleryItemState.Approved)
                {
                    return Json(new { success = false });
                }

                var gallery = await _database.GetGallery(item.GalleryId);
                if (gallery == null)
                {
                    return Json(new { success = false });
                }

                var userId = _identity.IsValid(User) ? _identity.GetUserId(User) : 0;
                var feedOpen = WeddingSchedule.CanSeeFeed(User, _identity);
                if (!feedOpen && (userId == 0 || item.UserId != userId))
                {
                    return Json(new { success = false });
                }

                var comments = (await _database.GetGalleryItemComments(id))
                    .OrderBy(c => c.Timestamp)
                    .Select(c => new
                    {
                        id = c.Id,
                        name = DisplayName(c.Username),
                        text = c.Value,
                        time = c.Timestamp.UtcDateTime.ToString("o"),
                        mine = userId > 0 && c.UserId == userId
                    });

                var source = $"/{Directories.Public.Uploads}/{gallery.Identifier}/{Uri.EscapeDataString(item.Title)}";

                return Json(new
                {
                    success = true,
                    id = item.Id,
                    type = item.MediaType.ToString().ToLower(),
                    src = source,
                    thumb = $"/{Directories.Public.Thumbnails}/{gallery.Identifier}/{Uri.EscapeDataString(Path.GetFileNameWithoutExtension(item.Title))}.webp",
                    filename = item.Title,
                    name = string.IsNullOrWhiteSpace(item.UploadedBy) || item.UploadedBy.Equals("Anonymous", StringComparison.OrdinalIgnoreCase) ? "A guest" : item.UploadedBy,
                    time = item.UploadedDate.UtcDateTime.ToString("o"),
                    caption = GetCaptions().TryGetValue(id, out var caption) ? caption : string.Empty,
                    likes = await _database.GetGalleryItemLikesCount(id),
                    liked = userId > 0 && await _database.CheckUserHasLikedGalleryItem(id, userId),
                    mine = userId > 0 && item.UserId == userId,
                    canDelete = (userId > 0 && item.UserId == userId) || WeddingSchedule.IsStaff(User, _identity),
                    signedIn = userId > 0,
                    feedOpen,
                    comments
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding post {id} failed - {ex?.Message}");
            }

            return Json(new { success = false });
        }

        /// <summary>The signed-in guest's own uploads, newest first (the "My photos" page).</summary>
        [HttpGet]
        public async Task<IActionResult> Mine()
        {
            try
            {
                if (!_identity.IsValid(User))
                {
                    return Json(new { success = true, items = Array.Empty<object>() });
                }

                var userId = _identity.GetUserId(User);
                var items = (await _database.GetGalleryItems(new GalleryItemSearch()
                {
                    UserId = userId,
                    ItemState = new GalleryItemStateFilter() { Approved = ItemOwner.UserOnly, Pending = ItemOwner.UserOnly }
                })) ?? new List<GalleryItemModel>();

                var galleries = new Dictionary<int, string>();
                var result = new List<object>();
                foreach (var item in items.Where(x => x.UserId == userId).OrderByDescending(x => x.UploadedDate))
                {
                    if (!galleries.TryGetValue(item.GalleryId, out var identifier))
                    {
                        identifier = (await _database.GetGallery(item.GalleryId))?.Identifier ?? string.Empty;
                        galleries[item.GalleryId] = identifier;
                    }

                    if (string.IsNullOrEmpty(identifier) || item.State != GalleryItemState.Approved)
                    {
                        continue;
                    }

                    result.Add(new
                    {
                        id = item.Id,
                        type = item.MediaType.ToString().ToLower(),
                        thumb = $"/{Directories.Public.Thumbnails}/{identifier}/{Uri.EscapeDataString(Path.GetFileNameWithoutExtension(item.Title))}.webp",
                        src = $"/{Directories.Public.Uploads}/{identifier}/{Uri.EscapeDataString(item.Title)}"
                    });
                }

                return Json(new { success = true, items = result });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding mine failed - {ex?.Message}");
            }

            return Json(new { success = false });
        }

        /// <summary>Guests may delete what they uploaded themselves, nothing else; the admin may delete anything.</summary>
        [HttpPost]
        public async Task<IActionResult> DeleteMine(int id)
        {
            try
            {
                if (!_identity.IsValid(User))
                {
                    return Json(new { success = false });
                }

                var item = await _database.GetGalleryItem(id);
                var userId = _identity.GetUserId(User);
                var staff = WeddingSchedule.IsStaff(User, _identity);
                if (item == null || (!staff && (item.UserId == null || item.UserId != userId)))
                {
                    return Json(new { success = false, message = "You can only delete your own photos." });
                }

                var gallery = await _database.GetGallery(item.GalleryId);
                if (gallery == null)
                {
                    return Json(new { success = false });
                }

                var filePath = Path.Combine(UploadsDirectory, gallery.Identifier, item.State == GalleryItemState.Pending ? "Pending" : string.Empty, item.Title);
                _fileHelper.DeleteFileIfExists(filePath);
                _fileHelper.DeleteFileIfExists(Path.Combine(ThumbnailsDirectory, gallery.Identifier, $"{Path.GetFileNameWithoutExtension(item.Title)}.webp"));
                await _database.DeleteGalleryItem(item);

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding delete {id} failed - {ex?.Message}");
            }

            return Json(new { success = false });
        }

        // ---------------------------------------------------------------- challenges and bingo

        public const int ChallengeGoal = 10;     // challenges for the badge
        private const int ChallengeExtra = 5;    // more handed out each time a set is finished

        private class BingoPhoto
        {
            public int ItemId { get; set; }
            public string Thumb { get; set; } = string.Empty;
        }

        /// <summary>Photo bingo: a square counts once the guest has uploaded a photo for it.</summary>
        private class BingoCard
        {
            public int Size { get; set; }   // 3 = 3 x 3, 5 = 5 x 5
            // Prompt ids, without the free square in the middle.
            public List<string> Squares { get; set; } = new();
            // prompt id -> the photo taken for it
            public Dictionary<string, BingoPhoto> Photos { get; set; } = new();
        }

        private class ChallengeStore
        {
            // userId -> completed challenge ids
            public Dictionary<string, List<string>> Done { get; set; } = new();
            // gallery item id -> the challenges the photo was taken for (used as its caption in the feed)
            public Dictionary<int, List<string>> ChallengePhotos { get; set; } = new();
            // userId -> display name at the time of the last activity
            public Dictionary<string, string> Names { get; set; } = new();
            // userId -> the guest's own challenges, in the order they were handed out
            public Dictionary<string, List<string>> Assigned { get; set; } = new();
            // userId -> the guest's bingo cards, small one first
            public Dictionary<string, List<BingoCard>> PhotoBingo { get; set; } = new();
        }

        private static readonly object CaptionLock = new object();
        private static Dictionary<int, string> CaptionCache = new();
        private static DateTime CaptionCacheTime = DateTime.MinValue;

        /// <summary>Captions by gallery item id, for photos taken for a challenge or a bingo square.</summary>
        public static IReadOnlyDictionary<int, string> GetCaptions()
        {
            try
            {
                var file = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!, Directories.Private.Config, "wedding-challenges.json");
                if (!System.IO.File.Exists(file))
                {
                    return new Dictionary<int, string>();
                }

                lock (CaptionLock)
                {
                    var written = System.IO.File.GetLastWriteTimeUtc(file);
                    if (written != CaptionCacheTime)
                    {
                        var store = JsonSerializer.Deserialize<ChallengeStore>(System.IO.File.ReadAllText(file)) ?? new ChallengeStore();
                        CaptionCache = store.ChallengePhotos.SelectMany(x => x.Value.Select(id => (Item: x.Key, Text: WeddingCaptions.ForChallenge(id))))
                            .Concat(store.PhotoBingo.Values.SelectMany(cards => cards).SelectMany(c => c.Photos).Select(x => (Item: x.Value.ItemId, Text: WeddingCaptions.ForBingo(x.Key))))
                            .Where(x => x.Text.Length > 0)
                            .GroupBy(x => x.Item)
                            .ToDictionary(g => g.Key, g => string.Join(" · ", g.Select(x => x.Text).Distinct()));
                        CaptionCacheTime = written;
                    }

                    return CaptionCache;
                }
            }
            catch
            {
                // A missing caption must never break the feed.
                return new Dictionary<int, string>();
            }
        }

        private async Task<ChallengeStore> ReadStore()
        {
            try
            {
                if (System.IO.File.Exists(ChallengesFile))
                {
                    return JsonSerializer.Deserialize<ChallengeStore>(await System.IO.File.ReadAllTextAsync(ChallengesFile)) ?? new ChallengeStore();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not read {ChallengesFile} - {ex?.Message}");
            }

            return new ChallengeStore();
        }

        private async Task SaveStore(ChallengeStore store)
        {
            var tmp = ChallengesFile + ".tmp";
            await System.IO.File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(store));
            System.IO.File.Move(tmp, ChallengesFile, true);
        }

        private async Task<IEnumerable<GalleryItemModel>> OwnItems()
        {
            var userId = _identity.GetUserId(User);
            return ((await _database.GetGalleryItems(new GalleryItemSearch()
            {
                UserId = userId,
                ItemState = new GalleryItemStateFilter() { Approved = ItemOwner.UserOnly, Pending = ItemOwner.UserOnly }
            })) ?? new List<GalleryItemModel>()).Where(x => x.UserId == userId);
        }

        private string CurrentGuestName()
        {
            var name = HttpContext.Session.GetString(SessionKey.Viewer.Identity);
            return !string.IsNullOrWhiteSpace(name) ? name : DisplayName(User.Identity?.Name);
        }

        /// <summary>
        /// Hands out the next random challenges, with at most 2 "find a guest who..." ones in a set of 10
        /// (1 in a set of 5), so nobody gets a list made only of those.
        /// </summary>
        private static List<string> PickChallenges(int size, ICollection<string> exclude)
        {
            var maxPeople = Math.Max(1, size / 5);
            var pool = WeddingChallenges.All.Where(c => !exclude.Contains(c.Id)).OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToList();
            var picked = new List<string>();
            var people = 0;
            foreach (var c in pool)
            {
                if (picked.Count >= size) break;
                if (c.People && people >= maxPeople) continue;
                if (c.People) people++;
                picked.Add(c.Id);
            }

            // Only "find a guest" ones left: use them rather than run dry.
            foreach (var c in pool.Where(c => !picked.Contains(c.Id)))
            {
                if (picked.Count >= size) break;
                picked.Add(c.Id);
            }

            return picked;
        }

        /// <summary>Makes sure the guest has a set, and a fresh one once every challenge in it is done.</summary>
        private static bool EnsureAssigned(ChallengeStore store, string userId)
        {
            var done = store.Done.TryGetValue(userId, out var d) ? d : new List<string>();
            if (!store.Assigned.TryGetValue(userId, out var assigned))
            {
                assigned = PickChallenges(ChallengeGoal, done);
                store.Assigned[userId] = assigned;
                return true;
            }

            if (assigned.All(done.Contains))
            {
                var more = PickChallenges(assigned.Count < ChallengeGoal ? ChallengeGoal - assigned.Count : ChallengeExtra, assigned.Union(done).ToList());
                if (more.Count > 0)
                {
                    assigned.AddRange(more);
                    return true;
                }
            }

            return false;
        }

        private object ChallengeState(ChallengeStore store, string userId)
        {
            var done = store.Done.TryGetValue(userId, out var d) ? d : new List<string>();
            var assigned = store.Assigned.TryGetValue(userId, out var a) ? a : new List<string>();

            // Show the first 10 until the badge, then each later set of 5 on its own.
            var start = assigned.Count <= ChallengeGoal ? 0 : ChallengeGoal + ((assigned.Count - ChallengeGoal - 1) / ChallengeExtra) * ChallengeExtra;
            var items = assigned.Skip(start)
                .Select(id => WeddingChallenges.All.FirstOrDefault(c => c.Id == id))
                .Where(c => c != null)
                .Select(c => new { id = c!.Id, emoji = c.Emoji, text = c.Text, done = done.Contains(c.Id) })
                .ToList();

            return new
            {
                success = true,
                goal = ChallengeGoal,
                count = done.Count,
                badge = done.Count >= ChallengeGoal,
                items,
                finished = items.All(x => x.done)
            };
        }

        [HttpGet]
        public async Task<IActionResult> Challenges()
        {
            if (!_identity.IsValid(User))
            {
                return Json(new { success = false });
            }

            var userId = _identity.GetUserId(User).ToString();
            await ChallengeLock.WaitAsync();
            try
            {
                var store = await ReadStore();
                if (EnsureAssigned(store, userId))
                {
                    await SaveStore(store);
                }

                return Json(ChallengeState(store, userId));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not load challenges - {ex?.Message}");
            }
            finally
            {
                ChallengeLock.Release();
            }

            return Json(new { success = false });
        }

        [HttpPost]
        public async Task<IActionResult> CompleteChallenge(string id, string? checksums = null)
        {
            if (!_identity.IsValid(User) || !WeddingChallenges.All.Any(c => c.Id == id))
            {
                return Json(new { success = false });
            }

            var userId = _identity.GetUserId(User).ToString();

            await ChallengeLock.WaitAsync();
            try
            {
                var store = await ReadStore();
                if (!store.Done.TryGetValue(userId, out var list))
                {
                    list = new List<string>();
                    store.Done[userId] = list;
                }

                var before = list.Count;
                if (!list.Contains(id))
                {
                    list.Add(id);
                }

                // Remember which of the guest's own photos were taken for it.
                var sent = (checksums ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (sent.Count > 0)
                {
                    foreach (var item in (await OwnItems()).Where(x => x.Checksum != null && sent.Contains(x.Checksum)))
                    {
                        if (!store.ChallengePhotos.TryGetValue(item.Id, out var ids))
                        {
                            store.ChallengePhotos[item.Id] = ids = new List<string>();
                        }

                        if (!ids.Contains(id))
                        {
                            ids.Add(id);
                        }
                    }
                }

                store.Names[userId] = CurrentGuestName();
                EnsureAssigned(store, userId);
                await SaveStore(store);

                return Json(new
                {
                    success = true,
                    count = list.Count,
                    badgeEarned = before < ChallengeGoal && list.Count >= ChallengeGoal,
                    state = ChallengeState(store, userId)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not save challenge '{id}' - {ex?.Message}");
            }
            finally
            {
                ChallengeLock.Release();
            }

            return Json(new { success = false });
        }

        // Everyone starts with a 3 x 3 card; filling it unlocks the 5 x 5 one.
        private static readonly int[] BingoSizes = { 3, 5 };

        private static bool IsBingoFull(BingoCard card)
        {
            return card.Squares.All(card.Photos.ContainsKey);
        }

        /// <summary>The prompt at a grid position, or null for the free square in the middle.</summary>
        private static string? BingoSquareAt(BingoCard card, int index)
        {
            var free = card.Size * card.Size / 2;
            return index == free ? null : card.Squares[index < free ? index : index - 1];
        }

        private static int BingoLineCount(BingoCard card)
        {
            var n = card.Size;
            var range = Enumerable.Range(0, n).ToArray();
            var lines = range.Select(r => range.Select(c => r * n + c))
                .Concat(range.Select(c => range.Select(r => r * n + c)))
                .Append(range.Select(i => i * (n + 1)))
                .Append(range.Select(i => (i + 1) * (n - 1)));
            return lines.Count(line => line.Select(i => BingoSquareAt(card, i)).All(id => id == null || card.Photos.ContainsKey(id)));
        }

        /// <summary>The guest's cards, handing out the first one, or the bigger one once the last is full.</summary>
        private static List<BingoCard> EnsureBingo(ChallengeStore store, string userId, out bool changed)
        {
            changed = false;
            if (!store.PhotoBingo.TryGetValue(userId, out var cards))
            {
                cards = new List<BingoCard>();
                store.PhotoBingo[userId] = cards;
            }

            if (cards.Count < BingoSizes.Length && (cards.Count == 0 || IsBingoFull(cards[^1])))
            {
                var size = BingoSizes[cards.Count];
                var used = cards.SelectMany(c => c.Squares).ToHashSet();
                cards.Add(new BingoCard()
                {
                    Size = size,
                    Squares = WeddingBingo.All.Where(p => !used.Contains(p.Id))
                        .OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
                        .Take(size * size - 1)
                        .Select(p => p.Id)
                        .ToList()
                });
                changed = true;
            }

            return cards;
        }

        private static object BingoState(List<BingoCard> cards)
        {
            var card = cards[^1];
            return new
            {
                success = true,
                size = card.Size,
                lines = BingoLineCount(card),
                count = card.Photos.Count,
                total = card.Squares.Count,
                hasBigger = cards.Count < BingoSizes.Length,
                finished = cards.Count == BingoSizes.Length && IsBingoFull(card),
                squares = Enumerable.Range(0, card.Size * card.Size).Select(i =>
                {
                    var id = BingoSquareAt(card, i);
                    if (id == null)
                    {
                        return new { id = "free", text = "Jilla & Charlie", marked = true, thumb = string.Empty, free = true };
                    }

                    var photo = card.Photos.TryGetValue(id, out var x) ? x : null;
                    return new { id, text = WeddingBingo.All.FirstOrDefault(p => p.Id == id)?.Text ?? string.Empty, marked = photo != null, thumb = photo?.Thumb ?? string.Empty, free = false };
                })
            };
        }

        [HttpGet]
        public async Task<IActionResult> Bingo()
        {
            if (!_identity.IsValid(User))
            {
                return Json(new { success = false });
            }

            var userId = _identity.GetUserId(User).ToString();
            await ChallengeLock.WaitAsync();
            try
            {
                var store = await ReadStore();
                var cards = EnsureBingo(store, userId, out var changed);
                if (changed)
                {
                    await SaveStore(store);
                }

                return Json(BingoState(cards));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not load bingo - {ex?.Message}");
            }
            finally
            {
                ChallengeLock.Release();
            }

            return Json(new { success = false });
        }

        /// <summary>
        /// Fills a bingo square with a photo the guest has just uploaded, found by its checksum.
        /// The photo must be the guest's own, and each square needs a different one.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> CompleteBingo(string id, string checksum)
        {
            if (!_identity.IsValid(User) || string.IsNullOrWhiteSpace(checksum) || !WeddingBingo.All.Any(p => p.Id == id))
            {
                return Json(new { success = false });
            }

            var userId = _identity.GetUserId(User).ToString();
            await ChallengeLock.WaitAsync();
            try
            {
                var item = (await OwnItems()).FirstOrDefault(x => string.Equals(x.Checksum, checksum, StringComparison.OrdinalIgnoreCase));
                if (item == null)
                {
                    return Json(new { success = false, message = "Someone already shared that photo. Please use a different one." });
                }

                var store = await ReadStore();
                var cards = EnsureBingo(store, userId, out _);
                var card = cards.FirstOrDefault(c => c.Squares.Contains(id));
                if (card == null)
                {
                    return Json(new { success = false });
                }

                if (cards.Any(c => c.Photos.Any(x => x.Value.ItemId == item.Id && x.Key != id)))
                {
                    return Json(new { success = false, message = "That photo is already on your card. Each square needs its own photo." });
                }

                var gallery = await _database.GetGallery(item.GalleryId);
                var linesBefore = BingoLineCount(card);
                var fullBefore = IsBingoFull(card);
                card.Photos[id] = new BingoPhoto()
                {
                    ItemId = item.Id,
                    Thumb = $"/{Directories.Public.Thumbnails}/{gallery?.Identifier}/{Uri.EscapeDataString(Path.GetFileNameWithoutExtension(item.Title))}.webp"
                };
                var lines = BingoLineCount(card);
                var cardFilled = !fullBefore && IsBingoFull(card);

                EnsureBingo(store, userId, out var bigger);
                store.Names[userId] = CurrentGuestName();
                await SaveStore(store);

                return Json(new { success = true, newBingo = lines > linesBefore, lines, cardFilled, bigger, state = BingoState(cards) });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Could not save bingo square '{id}' - {ex?.Message}");
            }
            finally
            {
                ChallengeLock.Release();
            }

            return Json(new { success = false });
        }

        [HttpGet]
        public async Task<IActionResult> Leaderboard()
        {
            var me = _identity.IsValid(User) ? _identity.GetUserId(User).ToString() : string.Empty;
            var store = await ReadStore();
            string NameOf(string id) => store.Names.TryGetValue(id, out var n) ? n : "A guest";

            var challenges = store.Done
                .Where(x => x.Value.Count > 0)
                .Select(x => new { id = x.Key, name = NameOf(x.Key), count = x.Value.Count })
                .OrderByDescending(x => x.count)
                .ThenBy(x => x.name)
                .Take(25)
                .Select(x => new { x.name, x.count, badge = x.count >= ChallengeGoal, me = x.id == me })
                .ToList();

            var bingo = store.PhotoBingo
                .Select(x => new { id = x.Key, name = NameOf(x.Key), lines = x.Value.Sum(BingoLineCount), count = x.Value.Sum(c => c.Photos.Count) })
                .Where(x => x.count > 0)
                .OrderByDescending(x => x.count)
                .ThenByDescending(x => x.lines)
                .ThenBy(x => x.name)
                .Take(25)
                .Select(x => new { x.name, x.lines, x.count, me = x.id == me })
                .ToList();

            // Most photos and videos shared, counted per guest account (or per name for older uploads).
            var photos = new List<object>();
            try
            {
                var items = await _database.GetGalleryItems(new GalleryItemSearch()
                {
                    ItemState = new GalleryItemStateFilter() { Approved = ItemOwner.All, Pending = ItemOwner.None }
                }) ?? new List<GalleryItemModel>();

                photos = items
                    .GroupBy(x => x.UserId != null ? $"u{x.UserId}" : $"n{(x.UploadedBy ?? string.Empty).Trim().ToLowerInvariant()}")
                    .Select(g =>
                    {
                        var latest = g.OrderByDescending(x => x.UploadedDate).First();
                        var name = string.IsNullOrWhiteSpace(latest.UploadedBy) || latest.UploadedBy.Equals("Anonymous", StringComparison.OrdinalIgnoreCase) ? "A guest" : latest.UploadedBy;
                        return new { key = g.Key, name, count = g.Count() };
                    })
                    .OrderByDescending(x => x.count)
                    .ThenBy(x => x.name)
                    .Take(25)
                    .Select(x => (object)new { x.name, x.count, me = me.Length > 0 && x.key == $"u{me}" })
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding photo leaderboard failed - {ex?.Message}");
            }

            return Json(new { challenges, bingo, photos, goal = ChallengeGoal });
        }
    }

    /// <summary>
    /// When the shared feed opens to guests. Before then guests only see their own photos.
    /// WEDDING_FEED=open|closed forces it; WEDDING_FEED_OPENS_AT (ISO time) moves the opening.
    /// </summary>
    public static class WeddingSchedule
    {
        // 7 AM Central on January 1, 2027
        private static readonly DateTimeOffset DefaultOpensAt = new DateTimeOffset(2027, 1, 1, 7, 0, 0, TimeSpan.FromHours(-6));

        public static DateTimeOffset OpensAt
        {
            get
            {
                var value = Environment.GetEnvironmentVariable("WEDDING_FEED_OPENS_AT");
                return !string.IsNullOrWhiteSpace(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DefaultOpensAt;
            }
        }

        public static bool IsOpen
        {
            get
            {
                var mode = (Environment.GetEnvironmentVariable("WEDDING_FEED") ?? "auto").Trim().ToLowerInvariant();
                if (mode == "open") return true;
                if (mode == "closed") return false;
                return DateTimeOffset.UtcNow >= OpensAt;
            }
        }

        /// <summary>The admin (not a guest account) always sees everything.</summary>
        public static bool IsStaff(ClaimsPrincipal? user, IIdentityHelper identity)
        {
            return user != null && identity.IsValid(user) && !WeddingController.IsGuestUsername(user.Identity?.Name);
        }

        public static bool CanSeeFeed(ClaimsPrincipal? user, IIdentityHelper identity)
        {
            return IsOpen || IsStaff(user, identity);
        }

        /// <summary>Seconds until the feed opens, or 0 once it has (for a timed page refresh).</summary>
        public static long SecondsUntilOpen
        {
            get
            {
                if (IsOpen) return 0;
                var mode = (Environment.GetEnvironmentVariable("WEDDING_FEED") ?? "auto").Trim().ToLowerInvariant();
                if (mode == "closed") return 0;
                return Math.Max(0, (long)Math.Ceiling((OpensAt - DateTimeOffset.UtcNow).TotalSeconds));
            }
        }
    }

    /// <summary>
    /// Feed captions for challenge and bingo photos. The prompts speak to the guest ("your table"),
    /// so those are reworded to read as the guest's own caption ("my table").
    /// </summary>
    public static class WeddingCaptions
    {
        private static readonly Dictionary<string, string> Challenge = new()
        {
            ["table"] = "A selfie with my whole table",
            ["newfriend"] = "Me with someone I just met",
            ["selfiestranger"] = "A selfie with three people I didn't know before tonight",
            ["bartender"] = "My bartender making my drink",
            ["bestdressed"] = "The best-dressed guest (my pick)",
            ["conga"] = "A conga line",
            ["jump"] = "My table, all jumping at once",
            ["goofy"] = "My goofiest face with someone",
            ["recreate"] = "Recreating an old photo with someone",
            ["candid"] = "A candid moment nobody noticed me catching",
            ["placecard"] = "My place card",
            ["centerpiece"] = "My table's centrepiece, from below",
            ["detail"] = "A tiny detail I love",
            ["menu"] = "My dinner, before the first bite",
            ["seat"] = "The view from my seat",
        };

        private static readonly Dictionary<string, string> Bingo = new()
        {
            ["birthmonth"] = "Me with someone born in my month",
            ["initial"] = "Me with someone who has my initial",
            ["samejob"] = "Me with someone in my line of work",
            ["oldestguest"] = "The wisest guest at my table",
            ["youngest"] = "The youngest guest I could find",
            ["yourtable"] = "Everyone at my table",
            ["othertable"] = "A table I'm not sitting at",
            ["strangers3"] = "Me with three people I just met",
            ["matching"] = "Me with someone wearing my color",
        };

        public static string ForChallenge(string id)
        {
            var c = WeddingChallenges.All.FirstOrDefault(x => x.Id == id);
            return c == null ? string.Empty : $"{(Challenge.TryGetValue(id, out var text) ? text : c.Text)} {c.Emoji}";
        }

        public static string ForBingo(string id)
        {
            var text = Bingo.TryGetValue(id, out var own) ? own : WeddingBingo.All.FirstOrDefault(x => x.Id == id)?.Text;
            return string.IsNullOrEmpty(text) ? string.Empty : char.ToUpperInvariant(text[0]) + text.Substring(1);
        }
    }

    /// <summary>
    /// Photo challenges: things people don't usually photograph at a wedding, so the album
    /// isn't 200 copies of the cake cutting. People = "find a guest who..." (at most 2 per set of 10).
    /// </summary>
    public static class WeddingChallenges
    {
        public record Challenge(string Id, string Emoji, string Text, bool People = false);

        public static readonly IReadOnlyList<Challenge> All = new List<Challenge>
        {
            // Guests to find
            new("europe", "✈️", "A guest who flew in from Europe", true),
            new("southamerica", "🌎", "A guest who flew in from South America", true),
            new("outofstate", "🚗", "A guest who travelled from out of state", true),
            new("eastcoast", "🗽", "A guest who travelled from the East Coast", true),
            new("westcoast", "🌊", "A guest who travelled from the West Coast", true),
            new("south", "🍑", "A guest who travelled from the South", true),
            new("southwest", "🌵", "A guest who travelled from the Southwest", true),
            new("travel", "🧳", "The guest who travelled the farthest", true),
            new("charliecollege", "🎓", "A guest who met Charlie in college", true),
            new("charliehigh", "🏫", "A guest who met Charlie in high school", true),
            new("charlieelementary", "🖍️", "A guest who met Charlie in elementary school", true),
            new("charliegrad", "📚", "A guest who met Charlie in grad school", true),
            new("jillacollege", "🎓", "A guest who met Jilla in college", true),
            new("jillahigh", "🏫", "A guest who met Jilla in high school", true),
            new("jillaelementary", "🖍️", "A guest who met Jilla in elementary school", true),
            new("jillagrad", "📚", "A guest who met Jilla in grad school", true),

            // People and moments
            new("siblings", "👯", "Siblings together, being siblings"),
            new("generations", "👵", "The oldest and youngest guests together"),
            new("grandparents", "🕺", "A grandparent dancing"),
            new("happytears", "🥹", "Happy tears"),
            new("laugh", "😂", "Someone mid-laugh"),
            new("table", "📸", "A selfie with your whole table"),
            new("newfriend", "🤝", "You with someone you just met"),
            new("selfiestranger", "🤳", "A selfie with three people you didn't know before tonight"),
            new("hands", "💍", "The hands of the longest-married couple here"),
            new("kids", "🧒", "Kids having the best time"),
            new("sleepy", "😴", "The first guest to look sleepy"),
            new("hug", "🫂", "The longest hug of the night"),
            new("storyteller", "🗣️", "Someone in the middle of telling a story"),
            new("teach", "👯‍♀️", "Someone teaching someone else a dance move"),
            new("glance", "👀", "Jilla and Charlie looking at each other when they think nobody's watching"),
            new("phonecall", "📱", "Someone on a video call with a person who couldn't make it"),
            new("tie", "👔", "Someone fixing someone else's tie or hair"),
            new("staff", "🧑‍🍳", "The people working hard behind the scenes"),
            new("bartender", "🧊", "Your bartender making your drink"),
            new("photographer", "📷", "The photographer, caught in the act"),
            new("dj", "🎧", "The DJ in their element"),
            new("veteran", "🎖️", "The guest who has been to the most weddings"),
            new("bestdressed", "🎩", "The best-dressed guest (your pick)"),
            new("cousins", "👨‍👩‍👧‍👦", "All the cousins in one photo"),
            new("highfive", "🙌", "Two people high-fiving"),
            new("singalong", "🎤", "A group singing along"),
            new("airguitar", "🎸", "Someone playing air guitar"),
            new("conga", "🚃", "A conga line (start one!)"),
            new("jump", "🦘", "Your table, all jumping at once"),
            new("heart", "🫶", "Hands making a heart"),
            new("goofy", "🤪", "Your goofiest face with someone"),
            new("recreate", "🖼️", "Recreate an old photo with someone"),
            new("resolution", "📝", "A guest showing their New Year's resolution"),
            new("candid", "🕵️", "A candid moment nobody noticed you catching"),
            new("lastone", "🍽️", "The last person still eating"),

            // Small things
            new("shoes", "👠", "Shoes kicked off under a table"),
            new("feet", "🦶", "The dance floor, feet only"),
            new("socks", "🧦", "The boldest socks in the room"),
            new("outfitdetail", "💎", "The best tie, bow tie or accessory"),
            new("hairdo", "💇", "The best hairdo of the night"),
            new("pomegranate", "🍎", "A pomegranate somewhere in the decor"),
            new("placecard", "🏷️", "Your place card"),
            new("centerpiece", "🌸", "Your table's centrepiece, from below"),
            new("detail", "🔎", "A tiny detail you love"),
            new("menu", "🥗", "Your dinner, before the first bite"),
            new("dessert", "🍰", "A half-eaten dessert"),
            new("drinks", "🍹", "The most colourful drink in the room"),
            new("cheersbelow", "🥂", "A cheers, shot from below the glasses"),
            new("lipstick", "💄", "A lipstick mark on a glass"),
            new("program", "📜", "Someone reading the program"),
            new("coats", "🧥", "The coat rack, piling up"),
            new("hat", "🎉", "Someone in a party hat"),
            new("noisemaker", "📯", "A noisemaker mid-blow"),
            new("confetti", "🎊", "Confetti in the air"),
            new("countdownclock", "⏰", "A clock at 11:59"),

            // The place
            new("depot", "🚂", "A detail of The Depot's old train-station building"),
            new("ceiling", "⬆️", "The ceiling above the dance floor"),
            new("emptyfloor", "🪩", "The dance floor before anyone is dancing"),
            new("corner", "🕯️", "The quietest corner of the party"),
            new("seat", "🪑", "The view from your seat"),
            new("sunset", "🌇", "The view outside"),
            new("snow", "❄️", "Snow, frost or anything wintry"),
            new("throughglass", "🍾", "The party seen through a glass"),
            new("reflection", "🪞", "A reflection: a mirror, a window or a spoon"),
            new("shadows", "🌙", "A shadow or silhouette"),
            new("blur", "💫", "A motion-blur dance photo"),
            new("love", "❤️", "Something that sums up Jilla and Charlie"),
        };
    }

    /// <summary>
    /// Photo bingo squares, read after "Take a photo of...". They get guests talking to each other
    /// as well as taking pictures. Short enough to fit a square on a phone.
    /// </summary>
    public static class WeddingBingo
    {
        public record Prompt(string Id, string Text);

        public static readonly IReadOnlyList<Prompt> All = new List<Prompt>
        {
            new("flew", "someone who flew here"),
            new("miles", "whoever travelled the farthest"),
            new("firstmpls", "someone new to Minneapolis"),
            new("mnnative", "a Minnesota native"),
            new("bornabroad", "someone born outside the US"),
            new("languages", "someone who speaks 3+ languages"),
            new("charlie20", "an old friend of Charlie's"),
            new("jilla20", "an old friend of Jilla's"),
            new("charliestory", "someone telling a Charlie story"),
            new("jillastory", "someone telling a Jilla story"),
            new("howmet", "someone who knows how the couple met"),
            new("firstmeet", "someone who just met the couple"),
            new("married25", "a couple married 25+ years"),
            new("newlywed", "newlyweds (not Jilla & Charlie)"),
            new("engaged", "an engaged couple"),
            new("advice", "someone giving marriage advice"),
            new("tradition", "someone sharing a family tradition"),
            new("birthmonth", "you with someone born in your month"),
            new("initial", "you with someone who has your initial"),
            new("samejob", "you with someone in your line of work"),
            new("twin", "a twin"),
            new("siblings", "siblings side by side"),
            new("lookalike", "two relatives who look alike"),
            new("threegens", "three generations together"),
            new("instrument", "someone playing air piano"),
            new("talent", "someone showing a hidden talent"),
            new("worm", "someone doing the worm"),
            new("cardtrick", "someone doing a magic trick"),
            new("handstand", "someone's best yoga pose"),
            new("lefty", "a lefty holding a pen"),
            new("pet", "someone showing their pet's photo"),
            new("phonebaby", "someone showing an old photo"),
            new("polarplunge", "someone who's done a polar plunge"),
            new("icefishing", "someone acting out ice fishing"),
            new("farm", "someone who grew up on a farm"),
            new("marathon", "a marathon runner's victory pose"),
            new("skydive", "someone who's been skydiving"),
            new("cook", "the best cook in their family"),
            new("teacher", "a teacher"),
            new("nurse", "someone who works in health care"),
            new("oldestguest", "the wisest guest at your table"),
            new("youngest", "the youngest guest you can find"),
            new("yourtable", "everyone at your table"),
            new("othertable", "a table you're not sitting at"),
            new("strangers3", "you with three people you just met"),
            new("matching", "you with someone wearing your color"),
            new("borrowed", "something borrowed"),
            new("heirloom", "jewelry with a story"),
            new("resolution", "someone acting out their resolution"),
            new("nyekiss", "someone blowing a kiss to 2027"),
            new("heartgroup", "a group making one big heart"),
            new("letters", "a group spelling J + C"),
            new("jump", "a group jumping"),
            new("thumbwar", "a thumb war"),
            new("handshake", "a secret handshake"),
            new("whisper", "someone whispering a secret"),
        };
    }
}
