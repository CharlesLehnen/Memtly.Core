using System.Reflection;
using Memtly.Core.BackgroundWorkers;
using Memtly.Core.Configurations;
using Memtly.Core.Constants;
using Memtly.Core.Helpers;
using Memtly.Core.Middleware;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;

namespace Memtly.Core.Extensions
{
    public static class StartupExtensions
    {
        public static void ConfigureCommunityServices(this IServiceCollection services)
        {
            services.ConfigureSharedServices();
        }

        public static void ConfigureEnterpriseServices(this IServiceCollection services)
        {
            services.ConfigureSharedServices();
        }

        public static void ConfigureSharedServices(this IServiceCollection services)
        {
            services.AddExceptionHandler<GlobalExceptionHandler>();
            services.AddProblemDetails();

            services.AddDependencyInjectionConfiguration();
            services.AddDatabaseConfiguration();
            services.AddLoggingConfiguration();
            services.AddWebClientConfiguration();
            services.AddNotificationConfiguration();
            services.AddLocalizationConfiguration();
            services.AddFfmpegConfiguration();

            services.AddHostedService<DirectoryScanner>();
            services.AddHostedService<NotificationReport>();
            services.AddHostedService<CleanupService>();

            services.AddResponseCaching();

            // Wedding: compress pages, scripts and styles (about 3 MB down to well under 1 MB).
            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
                options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(new[] { "image/svg+xml" });
            });
            services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
            services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
            services.AddRazorPages();
            services.AddControllersWithViews()
                .AddRazorRuntimeCompilation()
                .AddApplicationPart(typeof(Memtly.Core.MemtlyCore).Assembly);

            services.Configure<CookiePolicyOptions>(options =>
            {
                options.CheckConsentNeeded = context => true;
            });

            services.Configure<KestrelServerOptions>(options =>
            {
                options.Limits.MaxRequestBodySize = int.MaxValue;
            });

            services.Configure<FormOptions>(x =>
            {
                x.MultipartHeadersLengthLimit = Int32.MaxValue;
                x.MultipartBoundaryLengthLimit = Int32.MaxValue;
                x.MultipartBodyLengthLimit = Int64.MaxValue;
                x.ValueLengthLimit = Int32.MaxValue;
                x.BufferBodyLengthLimit = Int64.MaxValue;
                x.MemoryBufferThreshold = Int32.MaxValue;
            });

            var settings = services.BuildServiceProvider().GetRequiredService<ISettingsHelper>();
            var timeoutMins = settings.GetOrDefault(MemtlyConfiguration.Security.Sessions.TimeoutMins, 1440).Result;
            services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options =>
                {
                    options.Cookie.HttpOnly = false;
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(timeoutMins);

                    options.LoginPath = "/Account/Login";
                    options.AccessDeniedPath = $"/Error?Reason={ErrorCode.Unauthorized}";
                    options.SlidingExpiration = true;
                });
            services.AddSession(options => {
                options.IdleTimeout = TimeSpan.FromMinutes(timeoutMins);
                options.Cookie.MaxAge = TimeSpan.FromMinutes(timeoutMins);
                options.Cookie.Name = ".Memtly.Session";
                options.Cookie.IsEssential = true;
            });
            services.AddDataProtection()
                .SetApplicationName("Memtly")
                .PersistKeysToFileSystem(new DirectoryInfo(Directories.Private.Config));

            services.AddRequestTimeouts(options =>
            {
                options.AddPolicy("timeout_1h", TimeSpan.FromHours(1));
            });
        }

        public static void ConfigureCommunity(this IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.ConfigureShared(env);
        }

        public static void ConfigureEnterprise(this IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.ConfigureShared(env);
        }

        public static void ConfigureShared(this IApplicationBuilder app, IWebHostEnvironment env)
        {
            var config = app.ApplicationServices.GetRequiredService<IConfigHelper>();
            var settings = app.ApplicationServices.GetRequiredService<ISettingsHelper>();
            var logger = app.ApplicationServices.GetRequiredService<ILogger<MemtlyCore>>();

            logger.LogInformation($"Release Version - '{settings.GetReleaseVersion(4)}'");
            
            app.UseExceptionHandler();

            if (!env.IsDevelopment())
            {
                app.UseExceptionHandler("/Error");
                app.UseHsts();
            }

            if (settings.GetOrDefault(MemtlyConfiguration.Basic.ForceHttps, true).Result)
            {
                app.UseHttpsRedirection();
            }

            app.UseCookiePolicy();
            app.UseResponseCompression();

            // Wedding: load the gallery page once at start-up, so the first guest after a restart
            // doesn't wait for the server to warm up.
            app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                try
                {
                    var server = app.ApplicationServices.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>();
                    var address = server.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(address))
                    {
                        return;
                    }

                    address = address.Replace("://+", "://localhost").Replace("://*", "://localhost").Replace("://[::]", "://localhost").Replace("://0.0.0.0", "://localhost");
                    using var client = new HttpClient() { Timeout = TimeSpan.FromSeconds(60) };
                    await Task.Delay(1000);
                    await client.GetAsync($"{address.TrimEnd('/')}/");
                    logger.LogInformation("Wedding warm-up request done");
                }
                catch (Exception ex)
                {
                    logger.LogWarning($"Wedding warm-up skipped - {ex.Message}");
                }
            }));

            foreach (var dirName in $"{Directories.Public.Uploads},{Directories.Public.CustomResources},{Directories.Public.Thumbnails},{Directories.Public.TempFiles}".Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dirPath = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!, dirName);
                Directory.CreateDirectory(dirPath);

                // Wedding: uploads and thumbnails have unique names and never change, so phones may keep them.
                var cacheForever = !dirName.Equals(Directories.Public.TempFiles, StringComparison.OrdinalIgnoreCase);
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new PhysicalFileProvider(dirPath),
                    RequestPath = $"/{dirName}",
                    OnPrepareResponse = ctx =>
                    {
                        if (cacheForever)
                        {
                            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
                        }
                    }
                });
            }

            foreach (var dirName in $"{Directories.Private.Config}".Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dirPath = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!, dirName);
                Directory.CreateDirectory(dirPath);
            }

            if (config.GetOrDefault(MemtlyConfiguration.Security.Headers.Enabled, true))
            {
                try
                {
                    var baseUrl = settings.GetOrDefault(MemtlyConfiguration.Basic.BaseUrl, string.Empty).Result;
                    var baseUrlCSP = "http://localhost:* ws://localhost:*";
                    if (!string.IsNullOrWhiteSpace(baseUrl))
                    {
                        try
                        {
                            var uri = new Uri(baseUrl);
                            baseUrlCSP = !string.IsNullOrWhiteSpace(uri.Host) ? $"{uri.Scheme}://{uri.Host}:* {(uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws")}://{uri.Host}:*" : string.Empty;
                        }
                        catch { }
                    }

                    var umamiUrl = settings.GetOrDefault(MemtlyConfiguration.Trackers.Umami.Endpoint, string.Empty).Result;
                    var trackersUrlCSP = string.Empty;
                    if (!string.IsNullOrWhiteSpace(umamiUrl))
                    {
                        try
                        {
                            var uri = new Uri(umamiUrl);
                            if (!string.IsNullOrWhiteSpace(uri.Host))
                            {
                                trackersUrlCSP = $"{trackersUrlCSP} {uri.Scheme}://{uri.Host}:*".Trim();
                            }
                        }
                        catch { }
                    }

                    app.Use(async (context, next) =>
                    {
                        context.Response.Headers.Remove("X-Frame-Options");
                        context.Response.Headers.Append("X-Frame-Options", config.GetOrDefault(MemtlyConfiguration.Security.Headers.XFrameOptions, "SAMEORIGIN"));

                        context.Response.Headers.Remove("X-Content-Type-Options");
                        context.Response.Headers.Append("X-Content-Type-Options", config.GetOrDefault(MemtlyConfiguration.Security.Headers.XContentTypeOptions, "nosniff"));

                        context.Response.Headers.Remove("Content-Security-Policy");
                        context.Response.Headers.Append("Content-Security-Policy", config.GetOrDefault(MemtlyConfiguration.Security.Headers.CSP, $"default-src 'self' {(!string.IsNullOrWhiteSpace(baseUrlCSP) ? baseUrlCSP : "http://localhost:* ws://localhost:*")}; script-src 'self' 'unsafe-inline' 'unsafe-eval'{(!string.IsNullOrWhiteSpace(trackersUrlCSP) ? $" {trackersUrlCSP}" : string.Empty)}; style-src 'self' 'unsafe-inline'; media-src 'self' blob:; connect-src 'self' {(!string.IsNullOrWhiteSpace(baseUrlCSP) ? baseUrlCSP : "http://localhost:* ws://localhost:*")}{(!string.IsNullOrWhiteSpace(trackersUrlCSP) ? $" {trackersUrlCSP}" : string.Empty)}; font-src 'self'; img-src 'self' blob: https://github.com/ https://avatars.githubusercontent.com/ data:; frame-src 'self'; frame-ancestors 'self';"));

                        await next();
                    });
                }
                catch { }
            }

            // Wedding: serve the .br/.gz copies that publish already made of scripts and styles,
            // instead of compressing them again for every guest.
            var webRoot = env.WebRootPath;
            if (!string.IsNullOrEmpty(webRoot))
            {
                app.Use(async (context, next) =>
                {
                    var path = context.Request.Path.Value ?? string.Empty;
                    if (path.StartsWith("/_content/", StringComparison.OrdinalIgnoreCase)
                        && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)))
                    {
                        var accept = context.Request.Headers.AcceptEncoding.ToString();
                        foreach (var (encoding, extension) in new[] { ("br", ".br"), ("gzip", ".gz") })
                        {
                            if (accept.Contains(encoding, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(webRoot, (path + extension).TrimStart('/'))))
                            {
                                context.Request.Path = path + extension;
                                context.Response.Headers.ContentEncoding = encoding;
                                context.Response.Headers.Vary = "Accept-Encoding";
                                break;
                            }
                        }
                    }

                    await next();
                });
            }

            // Wedding: cache the app's own files. Webpack bundles and fonts never change under the same
            // name; other images are kept for a week.
            app.UseStaticFiles(new StaticFileOptions
            {
                ContentTypeProvider = new WeddingContentTypes(),
                OnPrepareResponse = ctx =>
                {
                    var path = ctx.Context.Request.Path.Value ?? string.Empty;
                    var versioned = ctx.Context.Request.Query.ContainsKey("v") || path.Contains("/dist/", StringComparison.OrdinalIgnoreCase) || path.Contains("/fonts/", StringComparison.OrdinalIgnoreCase);
                    ctx.Context.Response.Headers.CacheControl = versioned ? "public,max-age=31536000,immutable" : "public,max-age=604800";
                }
            });
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRequestLocalization();
            app.UseSession();
            app.UseRequestTimeouts();
            app.UseResponseCaching();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllerRoute(
                    name: "default",
                    pattern: "{controller}/{action}/{id?}",
                    defaults: new { controller = "Home", action = "Index" });
                endpoints.MapRazorPages();
            });
        }
    }

    /// <summary>Content types for precompressed copies: "main.js.br" is served as JavaScript.</summary>
    internal sealed class WeddingContentTypes : Microsoft.AspNetCore.StaticFiles.IContentTypeProvider
    {
        private readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider _inner = new();

        public bool TryGetContentType(string subpath, out string contentType)
        {
            if (subpath.EndsWith(".br", StringComparison.OrdinalIgnoreCase) || subpath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                subpath = subpath.Substring(0, subpath.Length - 3);
            }

            return _inner.TryGetContentType(subpath, out contentType!);
        }
    }
}
