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

        private class BingoCard
        {
            // 24 prompt ids; the free square sits in the middle of the 5 x 5 grid.
            public List<string> Squares { get; set; } = new();
            public List<string> Marked { get; set; } = new();
            // prompt id -> who the guest found
            public Dictionary<string, string> Who { get; set; } = new();
        }

        private class ChallengeStore
        {
            // userId -> completed challenge ids
            public Dictionary<string, List<string>> Done { get; set; } = new();
            // userId -> display name at the time of the last activity
            public Dictionary<string, string> Names { get; set; } = new();
            // userId -> the guest's own challenges, in the order they were handed out
            public Dictionary<string, List<string>> Assigned { get; set; } = new();
            // userId -> bingo card
            public Dictionary<string, BingoCard> Bingo { get; set; } = new();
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
        public async Task<IActionResult> CompleteChallenge(string id)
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

        // The 12 lines of a 5 x 5 card: rows, columns and both diagonals.
        private static readonly int[][] BingoLines = Enumerable.Range(0, 5).Select(r => Enumerable.Range(0, 5).Select(c => r * 5 + c).ToArray())
            .Concat(Enumerable.Range(0, 5).Select(c => Enumerable.Range(0, 5).Select(r => r * 5 + c).ToArray()))
            .Append(new[] { 0, 6, 12, 18, 24 })
            .Append(new[] { 4, 8, 12, 16, 20 })
            .ToArray();

        private static string BingoSquareAt(BingoCard card, int index)
        {
            return index == 12 ? "free" : card.Squares[index < 12 ? index : index - 1];
        }

        private static int BingoLineCount(BingoCard card)
        {
            return BingoLines.Count(line => line.All(i => i == 12 || card.Marked.Contains(BingoSquareAt(card, i))));
        }

        private static object BingoState(BingoCard card)
        {
            return new
            {
                success = true,
                lines = BingoLineCount(card),
                squares = Enumerable.Range(0, 25).Select(i =>
                {
                    var id = BingoSquareAt(card, i);
                    if (id == "free")
                    {
                        return new { id, text = "Jilla & Charlie", marked = true, who = string.Empty, free = true };
                    }

                    var prompt = WeddingBingo.All.FirstOrDefault(p => p.Id == id);
                    return new { id, text = prompt?.Text ?? string.Empty, marked = card.Marked.Contains(id), who = card.Who.TryGetValue(id, out var w) ? w : string.Empty, free = false };
                })
            };
        }

        private static BingoCard GetOrCreateCard(ChallengeStore store, string userId, out bool created)
        {
            created = false;
            if (store.Bingo.TryGetValue(userId, out var card) && card.Squares.Count == 24 && card.Squares.All(id => WeddingBingo.All.Any(p => p.Id == id)))
            {
                return card;
            }

            card = new BingoCard()
            {
                Squares = WeddingBingo.All.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).Take(24).Select(p => p.Id).ToList()
            };
            store.Bingo[userId] = card;
            created = true;
            return card;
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
                var card = GetOrCreateCard(store, userId, out var created);
                if (created)
                {
                    await SaveStore(store);
                }

                return Json(BingoState(card));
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

        [HttpPost]
        public async Task<IActionResult> MarkBingo(string id, bool marked, string? who)
        {
            if (!_identity.IsValid(User) || !WeddingBingo.All.Any(p => p.Id == id))
            {
                return Json(new { success = false });
            }

            who = (who ?? string.Empty).Trim();
            if (who.Length > 40)
            {
                return Json(new { success = false, message = "Please use a shorter name." });
            }

            if (HtmlSanitizer.MayContainXss(who))
            {
                return Json(new { success = false, message = "Please type just their name." });
            }

            var userId = _identity.GetUserId(User).ToString();
            await ChallengeLock.WaitAsync();
            try
            {
                var store = await ReadStore();
                var card = GetOrCreateCard(store, userId, out _);
                if (!card.Squares.Contains(id))
                {
                    return Json(new { success = false });
                }

                var before = BingoLineCount(card);
                card.Marked.Remove(id);
                card.Who.Remove(id);
                if (marked)
                {
                    card.Marked.Add(id);
                    if (who.Length > 0)
                    {
                        card.Who[id] = HtmlSanitizer.Sanitize(who).Trim();
                    }
                }

                store.Names[userId] = CurrentGuestName();
                await SaveStore(store);

                var after = BingoLineCount(card);
                return Json(new { success = true, newBingo = after > before, state = BingoState(card) });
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

            var bingo = store.Bingo
                .Where(x => x.Value.Marked.Count > 0)
                .Select(x => new { id = x.Key, name = NameOf(x.Key), lines = BingoLineCount(x.Value), count = x.Value.Marked.Count })
                .OrderByDescending(x => x.lines)
                .ThenByDescending(x => x.count)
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

    /// <summary>Bingo squares: "Find someone who..." Short enough to fit a square on a phone.</summary>
    public static class WeddingBingo
    {
        public record Prompt(string Id, string Text);

        public static readonly IReadOnlyList<Prompt> All = new List<Prompt>
        {
            new("howmet", "knows how Jilla and Charlie met"),
            new("charlie20", "has known Charlie 20+ years"),
            new("jilla20", "has known Jilla 20+ years"),
            new("charliestory", "has a funny story about Charlie"),
            new("jillastory", "has a funny story about Jilla"),
            new("firstmeet", "met the couple for the first time tonight"),
            new("married25", "has been married 25+ years (ask their secret)"),
            new("newlywed", "got married in the last two years"),
            new("engaged", "is engaged"),
            new("advice", "has great marriage advice"),
            new("weddingparty", "has been in a wedding party"),
            new("weddings5", "has been to 5+ weddings"),
            new("rehearsal", "was at the rehearsal dinner"),
            new("honeymoon", "knows where the honeymoon is"),
            new("middlename", "knows Jilla's or Charlie's middle name"),
            new("tradition", "has a wedding tradition from their family"),
            new("flew", "flew here"),
            new("miles1000", "travelled 1,000+ miles"),
            new("firstmpls", "is in Minneapolis for the first time"),
            new("mnnative", "is a Minnesota native"),
            new("polarplunge", "has done a polar plunge"),
            new("icefishing", "has been ice fishing"),
            new("bornabroad", "was born outside the US"),
            new("languages", "speaks 3+ languages"),
            new("states3", "has lived in 3+ states"),
            new("birthmonth", "shares your birthday month"),
            new("initial", "has your first initial"),
            new("twin", "has a twin"),
            new("oldestsib", "is the oldest of 3+ siblings"),
            new("pet", "has a pet (ask for a photo!)"),
            new("instrument", "plays an instrument"),
            new("talent", "has a hidden talent"),
            new("worm", "can do the worm"),
            new("cardtrick", "can do a card trick"),
            new("lefty", "is left-handed"),
            new("marathon", "has run a marathon"),
            new("skydive", "has been skydiving"),
            new("celebrity", "has met a celebrity"),
            new("train", "has taken a long train trip"),
            new("nye", "has a favourite New Year's Eve memory"),
            new("resolution", "kept last year's resolution"),
            new("sunrise", "has seen a New Year's Day sunrise"),
            new("book", "can recommend a great book"),
            new("restaurant", "knows a great Minneapolis restaurant"),
            new("farm", "grew up on a farm"),
            new("samejob", "works in your field"),
            new("movie", "loves the same movie as you"),
            new("cook", "is the best cook in their family"),
            new("dancer", "will be first on the dance floor"),
            new("borrowed", "is wearing something borrowed"),
        };
    }
}
