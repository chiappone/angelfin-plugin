using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AngelFin.Plugin.Api;
using AngelFin.Plugin.Enforcement;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Matching;
using AngelFin.Plugin.Preferences;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>PLG-024/PLG-025: bindings REST handlers + dashboard HTML, against fakes.</summary>
public class AngelFinEndpointsTests : IDisposable
{
    private static readonly Guid ItemId = Guid.NewGuid();

    private readonly string _tempDir;
    private readonly string _bindingDir;
    private readonly string _prefsDir;
    private readonly JsonBindingStore _bindings;
    private readonly JsonUserPreferencesStore _prefs;

    public AngelFinEndpointsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "angelfin-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _bindingDir = Path.Combine(_tempDir, "bindings");
        _prefsDir = Path.Combine(_tempDir, "prefs");
        _bindings = new JsonBindingStore(_bindingDir);
        _prefs = new JsonUserPreferencesStore(_prefsDir);
        PendingBindingRegistry.Shared.Reset();
        PendingBindingRegistry.Shared.Configure(true);
        AngelFinRuntime.BindingStore = _bindings;
        AngelFinRuntime.PreferencesStore = _prefs;
        AngelFinRuntime.Filters = new FilterLoader(
            NullLogger<FilterLoader>.Instance,
            new FilterLoadOptions { FilterDataDirectory = _tempDir });
    }

    public void Dispose()
    {
        PendingBindingRegistry.Shared.Reset();
        AngelFinRuntime.BindingStore = null;
        AngelFinRuntime.PreferencesStore = null;
        AngelFinRuntime.Filters = null;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private void SurfaceCandidate()
    {
        PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 7_200_500, "12345", null,
            new[]
            {
                new CandidateRevision { FilterId = "f1", RevisionId = "rev-1", EditionLabel = "theatrical", EditionRuntimeMs = 7_200_000 }
            },
            DateTimeOffset.UtcNow);
    }

    // ---- PLG-024: bindings endpoints ----

    [Fact]
    public void GetPending_ReturnsSurfacedCandidates()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.GetPending() as OkObjectResult;

        Assert.NotNull(result);
        var json = System.Text.Json.JsonSerializer.Serialize(result!.Value);
        Assert.Contains(ItemId.ToString("D"), json);
        Assert.Contains("f1", json);
    }

    [Fact]
    public void Accept_PersistsBinding_ViaBindingStore_AndClearsPending()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.Accept(new AngelFinBindingsController.BindingDecisionRequest(ItemId, "f1"));

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Contains("accepted", ok.Value?.ToString() ?? string.Empty);
        Assert.Null(PendingBindingRegistry.Shared.Find(ItemId));

        var binding = _bindings.Get(ItemId, "ms-1");
        Assert.NotNull(binding);
        Assert.Equal("f1", binding!.FilterId);
        Assert.Equal(MatchOutcome.Unconfirmed, binding.MatchOutcome); // user-accepted despite mismatch
        Assert.Equal(7_200_000, binding.Edition?.RuntimeMs);
        Assert.Equal(7_200_500, binding.Edition?.ItemRuntimeMs);
    }

    [Fact]
    public void Accept_UnknownItem_Returns404()
    {
        var controller = new AngelFinBindingsController();
        Assert.IsType<NotFoundObjectResult>(controller.Accept(
            new AngelFinBindingsController.BindingDecisionRequest(Guid.NewGuid(), null)));
    }

    [Fact]
    public void Reject_RemembersRejection_SoCandidateIsNotReSurfaced()
    {
        SurfaceCandidate();
        var controller = new AngelFinBindingsController();
        var result = controller.Reject(new AngelFinBindingsController.BindingDecisionRequest(ItemId, null));

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(PendingBindingRegistry.Shared.Find(ItemId));
        Assert.True(PendingBindingRegistry.Shared.IsRejected(ItemId, "ms-1"));

        // Same signature → not re-surfaced (stays report-only); new runtime → re-surfaced.
        Assert.Null(PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 7_200_500, "12345", null,
            new[] { new CandidateRevision { FilterId = "f1" } }, DateTimeOffset.UtcNow));
        Assert.NotNull(PendingBindingRegistry.Shared.Surface(
            ItemId, "ms-1", 9_000_000, "12345", null,
            new[] { new CandidateRevision { FilterId = "f1" } }, DateTimeOffset.UtcNow));
    }

    // ---- PLG-025: dashboard ----

    [Fact]
    public void Dashboard_RendersAllFourSections_AndNoToken()
    {
        SurfaceCandidate();
        ActivityLog.Shared.Record(new ActivityEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            EventType = "MUTE",
            SessionId = "sess-1",
            ItemTitle = "Test Movie",
            PositionMs = 10_000,
            ReportOnly = false
        });

        var controller = new AngelFinDashboardController();
        var result = controller.Index() as ContentResult;

        Assert.NotNull(result);
        Assert.Contains("text/html", result!.ContentType);
        var html = result.Content ?? string.Empty;
        Assert.Contains("<h2>Filters</h2>", html);
        Assert.Contains("<h2>Bindings", html);
        Assert.Contains("<h2>Preferences</h2>", html);
        Assert.Contains("<h2>Activity</h2>", html);
        Assert.Contains(ItemId.ToString("D"), html); // pending candidate rendered with accept/reject forms
        Assert.Contains("bindings/accept", html);
        Assert.Contains("prefs/save", html);
        Assert.Contains("sess-1", html); // activity event rendered
        Assert.DoesNotContain("Token", html, StringComparison.OrdinalIgnoreCase); // no keys/tokens
    }

    [Fact]
    public void PrefsSave_PersistsUserPreferencesFile()
    {
        var controller = new AngelFinDashboardController
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var result = controller.SavePreferences(new AngelFinDashboardController.PreferencesForm
        {
            UserId = "user-x",
            Mode = "report-only",
            Language = "on",
            SexNudity = "on",
            Violence = "on",
            Substances = "on",
            Misc = null,
            MinSeverity = "3",
            UserSeekGraceMs = "20000"
        });

        Assert.IsType<RedirectResult>(result);
        var saved = _prefs.Get("user-x");
        Assert.Equal(AngelFin.Plugin.Preferences.FilterMode.ReportOnly, saved.Mode);
        Assert.False(saved.Categories["misc"]);
        Assert.True(saved.Categories["substances"]);
        Assert.Equal(3, saved.MinSeverity);
        Assert.Equal(20_000, saved.UserSeekGraceMs);
        Assert.True(File.Exists(Path.Combine(_prefsDir, "users", "user-x.json")));
    }
}
