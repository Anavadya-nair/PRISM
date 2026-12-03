using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prism.Api.Data;
using Prism.Api.Services;
using Prism.Core.Workflow;

namespace Prism.Tests.Api;

/// <summary>Stub scoring service: returns a low fraud score, or fails when Down = true.</summary>
public class StubMl : HttpMessageHandler
{
    public bool Down { get; set; }
    public double Score { get; set; } = 0.10;
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        if (Down) throw new HttpRequestException("connection refused (stub)");
        var path = request.RequestUri!.AbsolutePath;
        string body = path switch
        {
            "/health" => """{"status":"ok","risk_model":null,"fraud_model":"stub-fraud"}""",
            "/v1/fraud/score" => $$"""{"claim_id":"x","model_version":"stub-fraud","anomaly_percentile":0.3,"anomaly_strength":0,"rule_score":0,"combined_score":{{Score.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"recommended_threshold":0.86,"hard_rule_triggered":false,"triggered_rules":[],"top_features":[]}""",
            _ => "{}",
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

public class PrismFactory : WebApplicationFactory<Program>
{
    public StubMl Ml { get; } = new();
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"prism-test-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_db}");
        builder.UseSetting("Worker:Enabled", "false");
        builder.UseSetting("Seed:Directory", "does-not-exist");
        builder.UseSetting("Clock:Today", "2026-12-01");
        builder.UseSetting("RateLimit:LoginPerMinute", "1000");
        builder.ConfigureServices(s => s.AddHttpClient<MlClient>().ConfigurePrimaryHttpMessageHandler(() => Ml));
    }

    public async Task SeedMinimalAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
        if (await db.Members.AnyAsync()) return;
        db.Providers.Add(new Provider { Id = "P1", Name = "Test Hospital, Kochi", City = "Kochi", State = "Kerala", Tier = 2, Specialty = "Multispeciality", Network = true });
        foreach (var (id, name) in new[] { ("M1", "Asha"), ("M2", "Ravi") })
        {
            db.Members.Add(new Member { Id = id, FirstName = name, LastName = "Test", Gender = "F", BirthDate = new DateOnly(1980, 1, 1), City = "Kochi", State = "Kerala", Tier = 2 });
            db.Policies.Add(new Policy { Id = "POL-" + id, PolicyNumber = "T/" + id, MemberId = id, ProductCode = "COMP", SumInsured = 500000, InceptionDate = new DateOnly(2020, 1, 1), EntryAge = 40 });
        }
        await db.SaveChangesAsync();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        foreach (var (email, mid) in new[] { ("t1@prism.local", "M1"), ("t2@prism.local", "M2") })
        {
            var u = new AppUser { UserName = email, Email = email, FullName = email, MemberId = mid };
            await users.CreateAsync(u, "Prism@2026");
            await users.AddToRoleAsync(u, Roles.Policyholder);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_db); } catch (IOException) { }
    }
}

public class ApiTests : IClassFixture<PrismFactory>
{
    private readonly PrismFactory _f;
    public ApiTests(PrismFactory f)
    {
        _f = f;
        _f.SeedMinimalAsync().GetAwaiter().GetResult();
    }

    private async Task<HttpClient> As(string email)
    {
        var c = _f.CreateClient();
        var res = await c.PostAsJsonAsync("/api/auth/login", new { email, password = "Prism@2026" });
        res.EnsureSuccessStatusCode();
        var tok = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tok);
        return c;
    }

    private static object ClaimBody(string key, string? member = null, bool docs = true) => new
    {
        idempotencyKey = key, memberId = member, providerId = "P1", claimType = "CASHLESS",
        admissionDate = "2026-11-01", dischargeDate = "2026-11-04", packageCode = "PKG-MED-PNEU", diagnosisCode = "233604007",
        diagnosisDescription = "Pneumonia", isAccident = false, roomCategory = "GENERAL",
        items = new[] { new { category = "ROOM_RENT", description = "Room", quantity = 3, unitPrice = 1500 }, new { category = "PHARMACY", description = "Medicines", quantity = 1, unitPrice = 6000 } },
        documentsDeclared = docs ? new[] { "PRE_AUTH_FORM", "DISCHARGE_SUMMARY", "FINAL_BILL", "INVESTIGATION_REPORTS", "ID_PROOF" } : Array.Empty<string>(),
        priorConditions = Array.Empty<object>(),
    };

    [Theory]
    [InlineData(null, "/api/claims", HttpStatusCode.Unauthorized)]
    [InlineData("t1@prism.local", "/api/claims", HttpStatusCode.Forbidden)]
    [InlineData("t1@prism.local", "/api/admin/audit", HttpStatusCode.Forbidden)]
    [InlineData("t1@prism.local", "/api/risk/overview", HttpStatusCode.Forbidden)]
    [InlineData("analyst@prism.local", "/api/members", HttpStatusCode.Forbidden)]
    [InlineData("analyst@prism.local", "/api/outreach", HttpStatusCode.Forbidden)]
    [InlineData("officer@prism.local", "/api/risk/overview", HttpStatusCode.Forbidden)]
    [InlineData("officer@prism.local", "/api/fraud/queue", HttpStatusCode.Forbidden)]
    [InlineData("officer@prism.local", "/api/claims", HttpStatusCode.OK)]
    [InlineData("analyst@prism.local", "/api/fraud/queue", HttpStatusCode.OK)]
    [InlineData("admin@prism.local", "/api/admin/audit/verify", HttpStatusCode.OK)]
    [InlineData("t1@prism.local", "/api/me/summary", HttpStatusCode.OK)]
    public async Task RoleBasedAccess(string? email, string url, HttpStatusCode expected)
    {
        var c = email is null ? _f.CreateClient() : await As(email);
        Assert.Equal(expected, (await c.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task ResubmissionWithSameKeyIsIdempotent()
    {
        var c = await As("t1@prism.local");
        var body = ClaimBody("idem-1");
        var r1 = await c.PostAsJsonAsync("/api/me/claims", WithType(body, "REIMBURSEMENT"));
        var r2 = await c.PostAsJsonAsync("/api/me/claims", WithType(body, "REIMBURSEMENT"));
        Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var id1 = (await r1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var id2 = (await r2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        Assert.Equal(id1, id2);
    }

    [Fact]
    public async Task PolicyholderCannotSeeAnotherMembersClaim()
    {
        var c1 = await As("t1@prism.local");
        var r = await c1.PostAsJsonAsync("/api/me/claims", WithType(ClaimBody("rls-1"), "REIMBURSEMENT"));
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var c2 = await As("t2@prism.local");
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"/api/me/claims/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c1.GetAsync($"/api/me/claims/{id}")).StatusCode);
    }

    [Fact]
    public async Task MlOutageNeverAutoApprovesAndNeverDoublePays()
    {
        var officer = await As("officer@prism.local");
        var r = await officer.PostAsJsonAsync("/api/claims/intake", ClaimBody("outage-1", "M2"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        _f.Ml.Down = true;
        await Process(id);
        await Process(id);
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
            var claim = await db.Claims.AsNoTracking().FirstAsync(c => c.Id == id);
            Assert.Equal(ClaimState.Adjudicated, claim.State);
            Assert.Equal(2, claim.ScoringAttempts);
            Assert.NotNull(claim.NextAttemptAt);
            Assert.False(await db.ClaimDecisions.AnyAsync(d => d.ClaimId == id));
        }

        _f.Ml.Down = false;
        await Process(id);
        await Process(id); // a second pass on a final claim must change nothing
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
            var claim = await db.Claims.AsNoTracking().FirstAsync(c => c.Id == id);
            Assert.Equal(ClaimState.Approved, claim.State);
            Assert.Equal(1, await db.ClaimDecisions.CountAsync(d => d.ClaimId == id));
            Assert.Equal(10500m, claim.FinalPayableAmount);
            Assert.True((await scope.ServiceProvider.GetRequiredService<AuditService>().VerifyAsync()).Valid);
        }
    }

    [Fact]
    public async Task HighAnomalyScoreGoesToHumanNotDenial()
    {
        var officer = await As("officer@prism.local");
        var r = await officer.PostAsJsonAsync("/api/claims/intake", ClaimBody("fraud-1", "M1"));
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        _f.Ml.Score = 0.99;
        try { await Process(id); }
        finally { _f.Ml.Score = 0.10; }
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrismDbContext>();
        Assert.Equal(ClaimState.FraudReview, (await db.Claims.AsNoTracking().FirstAsync(c => c.Id == id)).State);
        Assert.False(await db.ClaimDecisions.AnyAsync(d => d.ClaimId == id));
    }

    [Fact]
    public async Task MissingDocumentsWaitAndUploadResumes()
    {
        var c = await As("t1@prism.local");
        var r = await c.PostAsJsonAsync("/api/me/claims", WithType(ClaimBody("docs-1"), "REIMBURSEMENT"));
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await Process(id);
        using (var scope = _f.Services.CreateScope())
            Assert.Equal(ClaimState.AwaitingDocuments, (await scope.ServiceProvider.GetRequiredService<PrismDbContext>().Claims.AsNoTracking().FirstAsync(x => x.Id == id)).State);

        // A file whose content is not a PDF is rejected even with a .pdf name.
        var bad = new MultipartFormDataContent { { new StringContent("CLAIM_FORM"), "docType" }, { new ByteArrayContent("hello"u8.ToArray()), "file", "x.pdf" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync($"/api/me/claims/{id}/documents", bad)).StatusCode);

        foreach (var doc in new[] { "CLAIM_FORM", "DISCHARGE_SUMMARY", "FINAL_BILL", "PAYMENT_RECEIPTS", "INVESTIGATION_REPORTS", "ID_PROOF", "CANCELLED_CHEQUE" })
        {
            var form = new MultipartFormDataContent { { new StringContent(doc), "docType" }, { new ByteArrayContent("%PDF-1.4 test"u8.ToArray()), "file", $"{doc}.pdf" } };
            Assert.Equal(HttpStatusCode.OK, (await c.PostAsync($"/api/me/claims/{id}/documents", form)).StatusCode);
        }
        using (var scope = _f.Services.CreateScope())
            Assert.Equal(ClaimState.Received, (await scope.ServiceProvider.GetRequiredService<PrismDbContext>().Claims.AsNoTracking().FirstAsync(x => x.Id == id)).State);
        await Process(id);
        using (var scope = _f.Services.CreateScope())
            Assert.Equal(ClaimState.Approved, (await scope.ServiceProvider.GetRequiredService<PrismDbContext>().Claims.AsNoTracking().FirstAsync(x => x.Id == id)).State);
    }

    [Fact]
    public async Task RefreshTokenRotatesAndReuseIsRejected()
    {
        var c = _f.CreateClient();
        var login = await (await c.PostAsJsonAsync("/api/auth/login", new { email = "t1@prism.local", password = "Prism@2026" })).Content.ReadFromJsonAsync<JsonElement>();
        var rt = login.GetProperty("refreshToken").GetString();
        var r1 = await c.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rt });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var r2 = await c.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rt });
        Assert.Equal(HttpStatusCode.Unauthorized, r2.StatusCode);
    }

    [Fact]
    public async Task StraightThroughRateCountsClaimsWaitingInReview()
    {
        var officer = await As("officer@prism.local");
        var r = await officer.PostAsJsonAsync("/api/claims/intake", ClaimBody("stp-1", "M1"));
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        _f.Ml.Score = 0.99;
        try { await Process(id); }
        finally { _f.Ml.Score = 0.10; }

        var s = await (await officer.GetAsync("/api/claims/stats")).Content.ReadFromJsonAsync<JsonElement>();
        var byState = s.GetProperty("byState");
        int State(string k) => byState.TryGetProperty(k, out var v) ? v.GetInt32() : 0;
        var inReview = State("FraudReview") + State("SeniorReview");
        var routed = s.GetProperty("routed").GetInt32();
        Assert.True(inReview >= 1);
        Assert.Equal(s.GetProperty("finalised").GetInt32() + inReview, routed);
        Assert.Equal(Math.Round((double)s.GetProperty("automated").GetInt32() / routed, 4), s.GetProperty("straightThroughRate").GetDouble());
    }

    private async Task Process(string id)
    {
        using var scope = _f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ClaimProcessor>().ProcessAsync(id);
    }

    private static Dictionary<string, object?> WithType(object body, string type)
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(body))!;
        d["claimType"] = type;
        return d;
    }
}
