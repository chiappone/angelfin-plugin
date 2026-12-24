using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Discovery;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Config;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MediaBrowser.Common.Api;
using Xunit;

namespace AngelFin.Plugin.Tests.Security;

/// <summary>
/// SECURITY: every /AngelFin/* route requires a Jellyfin administrator
/// (RequiresElevation). The real ASP.NET Core pipeline is exercised with a
/// stub authentication scheme: no credentials -> 401, normal user -> 403,
/// administrator -> authorized; cross-site form posts without the header are
/// refused and change nothing. The anonymous allow list is empty: every
/// /AngelFin/* route (including /AngelFin, /AngelFin/dashboard,
/// /AngelFin/generate and /AngelFin/styles.css) requires an administrator.
/// </summary>
public sealed class RouteAuthorizationTests
{
    public const string AdminToken = "test-admin-token";
    public const string ApiKeyToken = "test-jellyfin-api-key";
    public const string UserToken = "test-user-token";
    public const string AdminHeader = "MediaBrowser Token=\"" + AdminToken + "\"";
    public const string ApiKeyHeader = "MediaBrowser Token=\"" + ApiKeyToken + "\"";
    public const string UserHeader = "MediaBrowser Token=\"" + UserToken + "\"";

    private sealed class StubAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestStub";

        public StubAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (string.IsNullOrWhiteSpace(header))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var match = Regex.Match(header, "Token=\"?([^\";]+)\"?");
            var token = match.Success
                ? match.Groups[1].Value
                : header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? header[7..].Trim()
                    : null;
            if (token is null)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string? role = token switch
            {
                AdminToken => "Administrator",
                // Jellyfin 12.4 CustomAuthenticationHandler.cs: IsApiKey =>
                // ClaimTypes.Role = UserRoles.Administrator; RequiresElevation
                // only requires that role claim, so an API-key header is
                // authorized exactly like an administrator session.
                ApiKeyToken => "Administrator",
                UserToken => "User",
                _ => null
            };
            if (role is null)
            {
                return Task.FromResult(AuthenticateResult.Fail("unknown test token"));
            }

            var identity = new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.Name, role == "Administrator" ? "admin" : "normal-user"),
                    new Claim(ClaimTypes.Role, role)
                },
                SchemeName);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProbe : ILlmModelProbe
    {
        public Task<LlmModelProbeResult> ProbeAsync(
            string baseUrl, string? apiKey = null, CancellationToken ct = default, string? provider = null) =>
            Task.FromResult(new LlmModelProbeResult
            {
                Ok = true,
                StatusCode = 200,
                Models = new[] { "test-model" },
                SelectedModel = "test-model",
                Detail = "ok"
            });
    }

    private sealed class AuthHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _temp;

        private AuthHost(WebApplication app, string temp)
        {
            _app = app;
            _temp = temp;
        }

        public HttpClient Client { get; private set; } = null!;
        public WebApplication App => _app;
        public string FiltersDir => Path.Combine(_temp, "filters");
        public string GenerationDir => Path.Combine(_temp, "generation");

        public static async Task<AuthHost> StartAsync()
        {
            var prevFilterDir = AngelFinRuntime.FilterDataDirectory;
            var prevGenerationDir = AngelFinRuntime.GenerationDirectory;
            var prevPrefs = AngelFinRuntime.PreferencesStore;
            var prevBindings = AngelFinRuntime.BindingStore;
            var prevFilters = AngelFinRuntime.Filters;
            var prevConfigStore = AngelFinGenerationConfigRuntime.ConfigStore;
            var prevProbeFactory = AngelFinGenerationConfigRuntime.ProbeFactory;
            var prevCommunityFactory = AngelFinRuntime.CommunityDraftClientFactory;
            var prevReportFactory = AngelFinRuntime.CommunityReportClientFactory;
            var prevPublicationStore = AngelFinRuntime.CommunityPublicationStore;
            var prevPublishToken = AngelFinRuntime.PublishTokenResolver;

            var temp = Path.Combine(Path.GetTempPath(), "af-auth-host-" + Guid.NewGuid().ToString("N"));
            var filters = Path.Combine(temp, "filters");
            var prefs = Path.Combine(temp, "prefs");
            var bindings = Path.Combine(temp, "bindings");
            var generation = Path.Combine(temp, "generation");
            Directory.CreateDirectory(filters);
            Directory.CreateDirectory(prefs);
            Directory.CreateDirectory(bindings);
            Directory.CreateDirectory(generation);

            AngelFinRuntime.FilterDataDirectory = filters;
            AngelFinRuntime.GenerationDirectory = generation;
            AngelFinRuntime.PreferencesStore = new JsonUserPreferencesStore(prefs);
            AngelFinRuntime.BindingStore = new JsonBindingStore(bindings);
            AngelFinRuntime.Filters = new FilterLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FilterLoader>.Instance,
                new FilterLoadOptions { FilterDataDirectory = filters });
            AngelFinGenerationConfigRuntime.ConfigStore = new GenerationConfigStore(generation);
            AngelFinGenerationConfigRuntime.ProbeFactory = () => new FakeProbe();
            AngelFinRuntime.CommunityDraftClientFactory = null;
            AngelFinRuntime.PublishTokenResolver = null;

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(RouteAuthorizationTests).Assembly.GetName().Name,
                EnvironmentName = Environments.Production
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services
                .AddAuthentication(StubAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, StubAuthHandler>(StubAuthHandler.SchemeName, null);
            builder.Services.AddAuthorization(options =>
            {
                options.AddPolicy(Policies.RequiresElevation, policy =>
                    policy.RequireAuthenticatedUser().RequireClaim(ClaimTypes.Role, "Administrator"));
            });
            builder.Services
                .AddControllers(options => options.Conventions.Add(new AngelFinAuthorizeConvention()))
                .AddApplicationPart(typeof(AngelFinClaimsController).Assembly)
                .AddApplicationPart(typeof(RouteAuthorizationTests).Assembly);
            builder.Services.AddSingleton<MediaBrowser.Controller.Library.ILibraryManager>(_ =>
                DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, EmptyLibraryManagerProxy>());

            var app = builder.Build();
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            var host = new AuthHost(app, temp);
            host.Restore = () =>
            {
                AngelFinRuntime.FilterDataDirectory = prevFilterDir;
                AngelFinRuntime.GenerationDirectory = prevGenerationDir;
                AngelFinRuntime.PreferencesStore = prevPrefs;
                AngelFinRuntime.BindingStore = prevBindings;
                AngelFinRuntime.Filters = prevFilters;
                AngelFinGenerationConfigRuntime.ConfigStore = prevConfigStore;
                AngelFinGenerationConfigRuntime.ProbeFactory = prevProbeFactory;
                AngelFinRuntime.CommunityDraftClientFactory = prevCommunityFactory;
                AngelFinRuntime.CommunityReportClientFactory = prevReportFactory;
                AngelFinRuntime.CommunityPublicationStore = prevPublicationStore;
                AngelFinRuntime.PublishTokenResolver = prevPublishToken;
            };
            host.Client = new HttpClient { BaseAddress = new Uri(app.Urls.First().TrimEnd('/')) };
            return host;
        }

        private Action? Restore { get; set; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            Restore?.Invoke();
            try { Directory.Delete(_temp, recursive: true); } catch { }
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string method, string path, string? authorization = null, string bodyKind = "form")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            if (bodyKind == "json")
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }
            else
            {
                request.Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>());
            }
        }
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return await client.SendAsync(request);
    }

    private static List<(string Method, string Path, bool IsJson)> ProtectedRoutes(WebApplication app)
    {
        var provider = app.Services.GetRequiredService<IActionDescriptorCollectionProvider>();
        var routes = new List<(string, string, bool)>();
        foreach (var descriptor in provider.ActionDescriptors.Items.OfType<ControllerActionDescriptor>())
        {
            if (descriptor.ControllerTypeInfo.Assembly != typeof(AngelFinClaimsController).Assembly)
            {
                continue;
            }

            if (AngelFinRouteAllowList.Contains(descriptor.ControllerTypeInfo.Name, descriptor.MethodInfo.Name))
            {
                continue;
            }

            var template = descriptor.AttributeRouteInfo?.Template;
            if (string.IsNullOrWhiteSpace(template))
            {
                continue;
            }

            var path = "/" + template.TrimStart('/')
                .Replace("{userId}", "00000000000000000000000000000000", StringComparison.Ordinal);
            var httpAttrs = descriptor.MethodInfo.GetCustomAttributes<HttpMethodAttribute>(inherit: true).ToList();
            foreach (var method in httpAttrs.SelectMany(a => a.HttpMethods).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var isJson = method == "POST" &&
                    (path.EndsWith("/test-connection", StringComparison.Ordinal) ||
                     path.EndsWith("/generation-config/models", StringComparison.Ordinal) ||
                     path.EndsWith("/generation-config", StringComparison.Ordinal) ||
                     path.EndsWith("/generation-jobs", StringComparison.Ordinal));
                var entry = (method.ToUpperInvariant(), path, isJson);
                if (!routes.Contains(entry))
                {
                    routes.Add(entry);
                }
            }
        }

        return routes;
    }

    [Fact]
    public async Task EveryProtectedRoute_401WithoutCredentials_403ForNormalUser_WorksForAdministrator()
    {
        await using var host = await AuthHost.StartAsync();
        var routes = ProtectedRoutes(host.App);

        Assert.NotEmpty(routes);
        Assert.Contains(routes, r => r.Path == "/AngelFin/claims");
        Assert.Contains(routes, r => r.Path == "/AngelFin/filters/delete");
        Assert.Contains(routes, r => r.Path == "/AngelFin/community/publish");
        Assert.Contains(routes, r => r.Path == "/AngelFin/generation-config/models");
        Assert.Contains(routes, r => r.Path == "/AngelFin/test-connection");
        Assert.Contains(routes, r => r.Path == "/AngelFin/generation-jobs");
        Assert.Contains(routes, r => r.Path == "/AngelFin/prefs/save");

        foreach (var (method, path, isJson) in routes)
        {
            using var anonymous = await SendAsync(host.Client, method, path, authorization: null, isJson ? "json" : "form");
            Assert.True(anonymous.StatusCode == HttpStatusCode.Unauthorized,
                $"{method} {path} without credentials -> {(int)anonymous.StatusCode} (expected 401)");

            using var normal = await SendAsync(host.Client, method, path, UserHeader, isJson ? "json" : "form");
            Assert.True(normal.StatusCode == HttpStatusCode.Forbidden,
                $"{method} {path} as normal user -> {(int)normal.StatusCode} (expected 403)");

            using var admin = await SendAsync(host.Client, method, path, AdminHeader, isJson ? "json" : "form");
            Assert.True((int)admin.StatusCode < 500 &&
                        admin.StatusCode != HttpStatusCode.Unauthorized &&
                        admin.StatusCode != HttpStatusCode.Forbidden,
                $"{method} {path} as administrator -> {(int)admin.StatusCode}");
        }
    }

    [Fact]
    public async Task JellyfinApiKeyHeader_SatisfiesRequiresElevation_LikeJellyfin124()
    {
        // Evidence: Jellyfin v12.4 AuthorizationContext.cs sets IsApiKey=true
        // for a valid API key token in "Authorization: MediaBrowser Token="…"".
        // CustomAuthenticationHandler.cs maps IsApiKey -> ClaimTypes.Role =
        // UserRoles.Administrator, and ApiServiceCollectionExtensions.cs
        // RequiresElevation just requires that Administrator role claim.
        await using var host = await AuthHost.StartAsync();

        using var claimsReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/claims");
        claimsReq.Headers.TryAddWithoutValidation("Authorization", ApiKeyHeader);
        claimsReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var claims = await host.Client.SendAsync(claimsReq);
        Assert.Equal(HttpStatusCode.OK, claims.StatusCode);
        Assert.Contains("\"plugin\":\"AngelFin\"", await claims.Content.ReadAsStringAsync());

        using var configReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/generation-config");
        configReq.Headers.TryAddWithoutValidation("Authorization", ApiKeyHeader);
        using var config = await host.Client.SendAsync(configReq);
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);

        using var importReq = new HttpRequestMessage(HttpMethod.Post, "/AngelFin/community/fetch");
        importReq.Headers.TryAddWithoutValidation("Authorization", ApiKeyHeader);
        importReq.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["filterId"] = "flt-nonexistent" });
        using var import = await host.Client.SendAsync(importReq);
        Assert.True((int)import.StatusCode < 500 &&
                    import.StatusCode != HttpStatusCode.Unauthorized &&
                    import.StatusCode != HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CrossSiteFormPost_WithoutHeader_IsRefusedAndChangesNothing()
    {
        await using var host = await AuthHost.StartAsync();
        Directory.CreateDirectory(host.FiltersDir);
        var filterPath = Path.Combine(host.FiltersDir, "flt_evil_keep.json");
        await File.WriteAllTextAsync(filterPath, """
            {
              "schemaVersion": 1,
              "filterId": "flt_evil_keep",
              "revisionId": "rev-evil",
              "work": { "tmdbId": 987654, "title": "Evil Test Film", "year": 2020, "mediaType": "movie" },
              "edition": { "name": "theatrical", "runtimeMs": 6000000 },
              "entries": []
            }
            """);

        // Cross-site form post (browser-style, no Authorization header).
        using var request = new HttpRequestMessage(HttpMethod.Post, "/AngelFin/filters/delete");
        request.Headers.TryAddWithoutValidation("Origin", "https://attacker.example");
        request.Headers.TryAddWithoutValidation("Referer", "https://attacker.example/page");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["filterId"] = "flt_evil_keep" });
        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(File.Exists(filterPath), "unauthenticated cross-site POST must not delete the filter file");

        // Same form post with a signed-in non-admin user is forbidden too.
        using var normalRequest = new HttpRequestMessage(HttpMethod.Post, "/AngelFin/filters/delete");
        normalRequest.Headers.TryAddWithoutValidation("Authorization", UserHeader);
        normalRequest.Headers.TryAddWithoutValidation("Origin", "https://attacker.example");
        normalRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["filterId"] = "flt_evil_keep" });
        using var normalResponse = await host.Client.SendAsync(normalRequest);
        Assert.Equal(HttpStatusCode.Forbidden, normalResponse.StatusCode);
        Assert.True(File.Exists(filterPath), "non-admin cross-site POST must not delete the filter file");

        // No preference file is written by an unauthenticated prefs/save form post.
        using var prefs = new HttpRequestMessage(HttpMethod.Post, "/AngelFin/prefs/save");
        prefs.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["userId"] = "victim", ["mode"] = "report-only" });
        using var prefsResponse = await host.Client.SendAsync(prefs);
        Assert.Equal(HttpStatusCode.Unauthorized, prefsResponse.StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(host.FiltersDir)!, "prefs"), "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NoAnonymousRoutes_DashboardGenerateStylesAllRequireAdmin_AdminGetsRealPages()
    {
        await using var host = await AuthHost.StartAsync();
        Directory.CreateDirectory(host.FiltersDir);
        await File.WriteAllTextAsync(Path.Combine(host.FiltersDir, "secret.json"), """
            {
              "schemaVersion": 1,
              "filterId": "flt_secret_title",
              "revisionId": "rev-secret",
              "work": { "tmdbId": 111222, "title": "Secret Filter Title", "year": 2020, "mediaType": "movie" },
              "edition": { "name": "theatrical", "runtimeMs": 6000000 },
              "entries": []
            }
            """);

        foreach (var route in new[] { "/AngelFin", "/AngelFin/dashboard", "/AngelFin/generate", "/AngelFin/styles.css" })
        {
            using var anonymous = await host.Client.GetAsync(route);
            Assert.True(anonymous.StatusCode == HttpStatusCode.Unauthorized,
                $"anonymous GET {route} -> {(int)anonymous.StatusCode} (expected 401)");

            using var normalReq = new HttpRequestMessage(HttpMethod.Get, route);
            normalReq.Headers.TryAddWithoutValidation("Authorization", UserHeader);
            using var normal = await host.Client.SendAsync(normalReq);
            Assert.Equal(HttpStatusCode.Forbidden, normal.StatusCode);
        }

        using var adminDashReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin");
        adminDashReq.Headers.TryAddWithoutValidation("Authorization", AdminHeader);
        using var adminDash = await host.Client.SendAsync(adminDashReq);
        Assert.Equal(HttpStatusCode.OK, adminDash.StatusCode);
        var adminHtml = await adminDash.Content.ReadAsStringAsync();
        Assert.Contains("<h2>Filters</h2>", adminHtml);
        Assert.Contains("Secret Filter Title", adminHtml);
        Assert.DoesNotContain("Open AngelFin from the Jellyfin dashboard", adminHtml);
        Assert.DoesNotContain("<script", adminHtml, StringComparison.OrdinalIgnoreCase);

        using var adminGenReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/generate");
        adminGenReq.Headers.TryAddWithoutValidation("Authorization", AdminHeader);
        using var adminGen = await host.Client.SendAsync(adminGenReq);
        Assert.Equal(HttpStatusCode.OK, adminGen.StatusCode);
        var genHtml = await adminGen.Content.ReadAsStringAsync();
        Assert.Contains("gen-search-input", genHtml);
        Assert.Contains("Generate a filter for a movie or series", genHtml);
        Assert.DoesNotContain("<script", genHtml, StringComparison.OrdinalIgnoreCase);

        using var adminStylesReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/styles.css");
        adminStylesReq.Headers.TryAddWithoutValidation("Authorization", AdminHeader);
        using var adminStyles = await host.Client.SendAsync(adminStylesReq);
        Assert.Equal(HttpStatusCode.OK, adminStyles.StatusCode);
        Assert.Contains("text/css", adminStyles.Content.Headers.ContentType?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task ClaimsEndpoint_RequiresAdmin_AndKeepsWatcherShape()
    {
        await using var host = await AuthHost.StartAsync();
        using var anonymous = await host.Client.GetAsync("/AngelFin/claims");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var normalReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/claims");
        normalReq.Headers.TryAddWithoutValidation("Authorization", UserHeader);
        using var normal = await host.Client.SendAsync(normalReq);
        Assert.Equal(HttpStatusCode.Forbidden, normal.StatusCode);

        using var adminReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/claims");
        adminReq.Headers.TryAddWithoutValidation("Authorization", AdminHeader);
        adminReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var admin = await host.Client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        var json = await admin.Content.ReadAsStringAsync();
        Assert.Contains("\"sessions\"", json);
        Assert.Contains("\"plugin\":\"AngelFin\"", json);
    }

    [Fact]
    public async Task NewUnattributedController_IsProtectedByDefaultConvention()
    {
        await using var host = await AuthHost.StartAsync();

        using var anonymous = await host.Client.GetAsync("/AngelFin/__test_unattributed/ping");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var normalReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/__test_unattributed/ping");
        normalReq.Headers.TryAddWithoutValidation("Authorization", UserHeader);
        using var normal = await host.Client.SendAsync(normalReq);
        Assert.Equal(HttpStatusCode.Forbidden, normal.StatusCode);

        using var adminReq = new HttpRequestMessage(HttpMethod.Get, "/AngelFin/__test_unattributed/ping");
        adminReq.Headers.TryAddWithoutValidation("Authorization", AdminHeader);
        using var admin = await host.Client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        Assert.Equal("pong", await admin.Content.ReadAsStringAsync());
    }

    [Fact]
    public void EveryAngelFinHttpAction_IsProtectedOrOnTheExplicitAllowList()
    {
        var controllers = typeof(AngelFinClaimsController).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t) &&
                        t.Namespace?.StartsWith("AngelFin.Plugin.Api", StringComparison.Ordinal) == true)
            .ToList();

        Assert.NotEmpty(controllers);
        var encounteredAllowList = new HashSet<(string, string)>();
        var unprotected = new List<string>();

        foreach (var controller in controllers)
        {
            var classAuth = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
            var classAllowAnonymous = controller.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any();
            foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                         .Where(m => m.GetCustomAttributes<HttpMethodAttribute>(inherit: true).Any() &&
                                     !m.GetCustomAttributes<NonActionAttribute>(inherit: true).Any()))
            {
                var key = (controller.Name, method.Name);
                var actionAllowAnonymous = method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any();
                var actionAuth = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
                var effectiveAuthorize = actionAuth.Concat(classAuth)
                    .Any(a => string.Equals(a.Policy, Policies.RequiresElevation, StringComparison.Ordinal));
                var allowListed = AngelFinRouteAllowList.Contains(controller.Name, method.Name);

                if (allowListed)
                {
                    encounteredAllowList.Add(key);
                }
                // The explicit allow list is empty: any allow-listed entry or any
                // [AllowAnonymous] action would be caught by the assertions below.

                if (actionAllowAnonymous || classAllowAnonymous)
                {
                    unprotected.Add($"{controller.Name}.{method.Name}: [AllowAnonymous] is not on the explicit allow list");
                    continue;
                }

                if (!effectiveAuthorize)
                {
                    unprotected.Add($"{controller.Name}.{method.Name}: missing [Authorize(Policy = RequiresElevation)]");
                }
            }
        }

        Assert.Empty(unprotected);
        Assert.Equal(AngelFinRouteAllowList.Entries.OrderBy(x => x), encounteredAllowList.OrderBy(x => x));
        Assert.Empty(AngelFinRouteAllowList.Entries); // anonymous allow list is empty
        Assert.Equal("RequiresElevation", Policies.RequiresElevation);
    }

    [Fact]
    public void Convention_AddsRequiresElevationToUnattributedPluginController()
    {
        // Directly validate the convention protection path for a controller with
        // no [Authorize] attribute, in addition to the real-host test above.
        var convention = new AngelFinAuthorizeConvention();
        var controllerType = typeof(UnattributedProbeController).GetTypeInfo();
        var model = new ControllerModel(controllerType, new List<object>());
        convention.Apply(model);
        Assert.Contains(model.Filters,
            f => f is Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter);
    }

    /// <summary>Minimal ILibraryManager proxy for the test host: empty search results.</summary>
    public class EmptyLibraryManagerProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "GetItemList")
            {
                return new List<MediaBrowser.Controller.Entities.BaseItem>();
            }

            return targetMethod?.ReturnType.IsValueType == true && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}
