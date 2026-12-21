using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AngelFin.Plugin.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace AngelFin.Plugin.Tests.Api;

/// <summary>
/// POST /AngelFin/filters/delete: form or JSON filterId → local filter
/// document deletion. Exact JSON property names: ok, filterId, deleted,
/// filesDeleted, file, error; status codes 200 / 400 / 404 / 503.
/// </summary>
public sealed class AngelFinFiltersControllerTests : IDisposable
{
    private const string MovieJson = """
        {
          "schemaVersion": 1,
          "filterId": "flt_test_1999",
          "revisionId": "rev-1",
          "work": { "title": "Test Movie", "year": 1999, "mediaType": "movie" },
          "edition": { "name": "theatrical", "runtimeMs": 8280000 },
          "entries": []
        }
        """;

    private readonly string _dir;
    private readonly string? _priorDirectory;

    public AngelFinFiltersControllerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "angelfin-filters-ctrl-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _priorDirectory = AngelFinRuntime.FilterDataDirectory;
        AngelFinRuntime.FilterDataDirectory = _dir;
    }

    public void Dispose()
    {
        AngelFinRuntime.FilterDataDirectory = _priorDirectory;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string SeedFilter(string fileName = "flt_test_1999.json")
    {
        var path = Path.Combine(_dir, fileName);
        File.WriteAllText(path, MovieJson);
        return path;
    }

    private static DefaultHttpContext FormContext(Dictionary<string, string> fields)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new FormCollection(
            fields.ToDictionary(kv => kv.Key, kv => new StringValues(kv.Value)));
        return context;
    }

    private static DefaultHttpContext JsonContext(string json)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return context;
    }

    private static AngelFinFiltersController ControllerWith(DefaultHttpContext context) =>
        new() { ControllerContext = new ControllerContext { HttpContext = context } };

    private static JsonElement Json(object? value) =>
        JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DeleteCore_BlankId_Returns400_WithErrorShape(string? filterId)
    {
        var result = new AngelFinFiltersController().DeleteCore(filterId);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(400, bad.StatusCode);
        var json = Json(bad.Value);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal("filterId is required", json.GetProperty("error").GetString());
    }

    [Fact]
    public void DeleteCore_UnknownId_Returns404()
    {
        var result = new AngelFinFiltersController().DeleteCore("flt_missing");

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(404, notFound.StatusCode);
        var json = Json(notFound.Value);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal("no filter file found for filterId flt_missing", json.GetProperty("error").GetString());
    }

    [Fact]
    public void DeleteCore_DeletesFile_Returns200_WithExactJsonShape()
    {
        var path = SeedFilter();

        var result = new AngelFinFiltersController().DeleteCore("flt_test_1999");

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(200, ok.StatusCode);
        var json = Json(ok.Value);
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("flt_test_1999", json.GetProperty("filterId").GetString());
        Assert.True(json.GetProperty("deleted").GetBoolean());
        Assert.Equal(1, json.GetProperty("filesDeleted").GetInt32());
        Assert.Equal("flt_test_1999.json", json.GetProperty("file").GetString());
        Assert.False(json.TryGetProperty("error", out _));
        Assert.False(File.Exists(path));

        // Second call: the file is gone → 404.
        var second = new AngelFinFiltersController().DeleteCore("flt_test_1999");
        Assert.IsType<NotFoundObjectResult>(second);
    }

    [Fact]
    public void DeleteCore_DirectoryUnset_Returns503()
    {
        AngelFinRuntime.FilterDataDirectory = null;

        var result = new AngelFinFiltersController().DeleteCore("flt_test_1999");

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, status.StatusCode);
        var json = Json(status.Value);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal("filter data directory unavailable", json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_FormPost_DeletesFile()
    {
        var path = SeedFilter();
        var controller = ControllerWith(FormContext(new Dictionary<string, string>
        {
            ["filterId"] = "flt_test_1999"
        }));

        var result = await controller.Delete();

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = Json(ok.Value);
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("flt_test_1999", json.GetProperty("filterId").GetString());
        Assert.True(json.GetProperty("deleted").GetBoolean());
        Assert.Equal(1, json.GetProperty("filesDeleted").GetInt32());
        Assert.Equal("flt_test_1999.json", json.GetProperty("file").GetString());
        Assert.False(File.Exists(path));

        var second = await ControllerWith(FormContext(new Dictionary<string, string>
        {
            ["filterId"] = "flt_test_1999"
        })).Delete();
        Assert.IsType<NotFoundObjectResult>(second);
    }

    [Fact]
    public async Task Delete_FormPost_BlankId_Returns400()
    {
        var controller = ControllerWith(FormContext(new Dictionary<string, string>
        {
            ["filterId"] = "  "
        }));

        var result = await controller.Delete();

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("filterId is required", Json(bad.Value).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_JsonBody_DeletesFile()
    {
        var path = SeedFilter();
        var controller = ControllerWith(JsonContext("""{ "filterId": "flt_test_1999" }"""));

        var result = await controller.Delete();

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = Json(ok.Value);
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("flt_test_1999", json.GetProperty("filterId").GetString());
        Assert.True(json.GetProperty("deleted").GetBoolean());
        Assert.Equal(1, json.GetProperty("filesDeleted").GetInt32());
        Assert.Equal("flt_test_1999.json", json.GetProperty("file").GetString());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Delete_MalformedJsonBody_ToleratedAsNull_Returns400()
    {
        var controller = ControllerWith(JsonContext("{ not json"));

        var result = await controller.Delete();

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("filterId is required", Json(bad.Value).GetProperty("error").GetString());
    }
}
