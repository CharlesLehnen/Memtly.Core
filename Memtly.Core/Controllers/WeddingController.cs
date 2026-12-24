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
                    return Json(new { success = false, message = "Please type your first name." });
                }

                name = HtmlSanitizer.Sanitize(name).Trim();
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
                    signedIn = userId > 0,
                    comments
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Wedding post {id} failed - {ex?.Message}");
            }

            return Json(new { success = false });
        }

        /// <summary>Guests may delete what they uploaded themselves, nothing else.</summary>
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
                if (item == null || item.UserId == null || item.UserId != userId)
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

        // ---------------------------------------------------------------- challenges

        private class ChallengeStore
        {
            // userId -> completed challenge ids
            public Dictionary<string, List<string>> Done { get; set; } = new();
            // userId -> display name at the time of the last completion
            public Dictionary<string, string> Names { get; set; } = new();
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

        private string CurrentGuestName()
        {
            var name = HttpContext.Session.GetString(SessionKey.Viewer.Identity);
            return !string.IsNullOrWhiteSpace(name) ? name : DisplayName(User.Identity?.Name);
        }

        [HttpGet]
        public async Task<IActionResult> Challenges()
        {
            var userId = _identity.IsValid(User) ? _identity.GetUserId(User).ToString() : string.Empty;
            var store = await ReadStore();
            var done = userId.Length > 0 && store.Done.TryGetValue(userId, out var list) ? list : new List<string>();

            return Json(new
            {
                challenges = WeddingChallenges.All.Select(c => new { id = c.Id, emoji = c.Emoji, text = c.Text }),
                done
            });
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

                if (!list.Contains(id))
                {
                    list.Add(id);
                }

                store.Names[userId] = CurrentGuestName();

                var tmp = ChallengesFile + ".tmp";
                await System.IO.File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(store));
                System.IO.File.Move(tmp, ChallengesFile, true);

                return Json(new { success = true, count = list.Count });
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

        [HttpGet]
        public async Task<IActionResult> Leaderboard()
        {
            var me = _identity.IsValid(User) ? _identity.GetUserId(User).ToString() : string.Empty;
            var store = await ReadStore();

            var rows = store.Done
                .Where(x => x.Value.Count > 0)
                .Select(x => new { id = x.Key, name = store.Names.TryGetValue(x.Key, out var n) ? n : "A guest", count = x.Value.Count })
                .OrderByDescending(x => x.count)
                .ThenBy(x => x.name)
                .Take(25)
                .Select(x => new { x.name, x.count, me = x.id == me });

            return Json(new { rows });
        }
    }

    public static class WeddingChallenges
    {
        public record Challenge(string Id, string Emoji, string Text);

        public static readonly IReadOnlyList<Challenge> All = new List<Challenge>
        {
            new("kiss", "💋", "Jilla and Charlie kissing"),
            new("siblings", "👯", "A photo of siblings together"),
            new("dancing", "💃", "People tearing up the dance floor"),
            new("green", "💚", "Someone wearing green"),
            new("gold", "✨", "Something sparkly and gold"),
            new("midnight", "🎆", "The midnight countdown"),
            new("newyearkiss", "🥂", "A New Year's kiss (any couple!)"),
            new("generations", "👵", "The oldest and youngest guests together"),
            new("grandparents", "🕺", "A grandparent dancing"),
            new("happytears", "🥹", "Happy tears"),
            new("laugh", "😂", "Someone mid-laugh"),
            new("table", "📸", "A selfie with your whole table"),
            new("newfriend", "🤝", "You with someone you just met"),
            new("couple", "💑", "A selfie with the bride and groom"),
            new("toast", "🥂", "A toast, mid-speech"),
            new("cake", "🎂", "The cake, before anyone cuts it"),
            new("shoes", "👠", "Shoes kicked off on the dance floor"),
            new("pomegranate", "🍎", "A pomegranate somewhere in the decor"),
            new("hands", "💍", "The hands of the longest-married couple here"),
            new("kids", "🧒", "Kids having the best time"),
            new("dessert", "🍰", "Someone sneaking a second dessert"),
            new("bestdressed", "🎩", "The best-dressed guest (your pick)"),
            new("dancemove", "🪩", "The wildest dance move of the night"),
            new("seat", "🪑", "The view from your seat"),
            new("detail", "🌸", "A tiny detail you love"),
            new("parents", "❤️", "The parents of the couple"),
            new("bar", "🍸", "Cheers at the bar"),
            new("photographer", "📷", "The photographer, caught in the act"),
            new("travel", "✈️", "The guest who travelled the farthest"),
            new("recreate", "🖼️", "Recreate an old photo with someone"),
        };
    }
}
