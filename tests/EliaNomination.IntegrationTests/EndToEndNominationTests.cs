using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Enums;
using EliaNomination.Infrastructure.EliaB2B;
using EliaNomination.Infrastructure.Persistence;
using EliaNomination.Web.Api;
using EliaNomination.Web.Realtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace EliaNomination.IntegrationTests;

public sealed class EliaWebAppFactory : WebApplicationFactory<Program>, IDisposable
{
    private readonly string _sqliteDbPath = Path.Combine(Path.GetTempPath(), $"elia-inttest-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["Database:SeedDemoSchedules"] = "false",
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={_sqliteDbPath}",
                ["EliaB2B:Environment"] = "Mock",
                ["EliaB2B:EndpointUrl"] = "http://localhost/mock-elia/b2b/v1/schedules",
                ["EliaB2B:SchemasDirectory"] = "schemas/elia",
                ["Workers:EnableWatchdog"] = "false"
            });
        });

        builder.ConfigureServices(services =>
        {
            // Route outbound EliaB2BHttpClient calls directly into the TestServer pipeline without re-entering CreateClient()
            services.AddScoped<IEliaB2BClient>(sp =>
            {
                var testHttpClient = new HttpClient(Server.CreateHandler())
                {
                    BaseAddress = Server.BaseAddress
                };
                var xmlSvc = sp.GetRequiredService<IEliaXmlService>();
                var opts = sp.GetRequiredService<IOptions<EliaB2BOptions>>();
                var tp = sp.GetRequiredService<TimeProvider>();
                var log = sp.GetRequiredService<ILogger<EliaB2BHttpClient>>();
                return new EliaB2BHttpClient(testHttpClient, xmlSvc, opts, tp, log);
            });
        });
    }

    public new void Dispose()
    {
        base.Dispose();
        try
        {
            if (File.Exists(_sqliteDbPath)) File.Delete(_sqliteDbPath);
        }
        catch { /* ignore temp cleanup */ }
    }
}

public class EndToEndNominationTests
{
    [Fact]
    public async Task RestApi_Rejects_Missing_ApiKey_And_HealthProbes_Report_Healthy()
    {
        using var factory = new EliaWebAppFactory();
        using var client = factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        var unauth = await client.GetAsync("/api/v1/access-points");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }

    [Fact]
    public async Task FullFlow_PurchaseIngestion_Idempotency_B2B_Xsd_Ack_Nack_SignalR_And_B2C_Fallback_Export()
    {
        using var factory = new EliaWebAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", DatabaseInitializer.DefaultDevApiKey);

        // Future delivery date so Day-Ahead gate is open
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(5));
        var hourlyMwh = Enumerable.Range(0, 24).Select(h => 20.0m + (h % 6) * 1.24m).ToList();

        var requestDto = new ApiPurchaseRequestDto(
            DeliveryDate: deliveryDate,
            Values: hourlyMwh,
            Unit: PowerUnit.MWh,
            Resolution: CurveResolution.PT60M,
            SubmitImmediatelyIfApproved: true);

        // 1. Ingest with Idempotency-Key & immediate submission to Mock Elia B2B
        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/purchases")
        {
            Content = JsonContent.Create(requestDto)
        };
        reqMsg.Headers.Add("Idempotency-Key", "etrm-batch-001");

        var resp = await client.SendAsync(reqMsg);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var result = await resp.Content.ReadFromJsonAsync<IngestPurchaseResult>();
        Assert.NotNull(result);
        Assert.Equal(1, result!.RevisionNumber);
        Assert.True(result.SubmittedToElia);
        Assert.Equal(ScheduleStatus.Accepted, result.Status);
        Assert.Equal("A01", result.EliaReasonCode);
        Assert.False(result.WasIdempotentReplay);

        // 2. Replay identical Idempotency-Key -> returns replay without creating v2
        using var replayMsg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/purchases")
        {
            Content = JsonContent.Create(requestDto)
        };
        replayMsg.Headers.Add("Idempotency-Key", "etrm-batch-001");
        var replayResp = await client.SendAsync(replayMsg);
        var replayResult = await replayResp.Content.ReadFromJsonAsync<IngestPurchaseResult>();
        Assert.True(replayResult!.WasIdempotentReplay);
        Assert.Equal(1, replayResult.RevisionNumber);

        // 3. Verify B2C Fallback CSV export & B2B CIM XML export endpoints
        var csvResp = await client.GetAsync($"/downloads/schedules/{result.ScheduleId}/b2c-csv");
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        string csvText = await csvResp.Content.ReadAsStringAsync();
        Assert.Contains("OfftakeMW", csvText);
        Assert.Equal(97, csvText.Trim().Split('\n').Length); // header + 96 quarters

        var xmlResp = await client.GetAsync($"/downloads/schedules/{result.ScheduleId}/b2b-xml");
        Assert.Equal(HttpStatusCode.OK, xmlResp.StatusCode);
        string xmlText = await xmlResp.Content.ReadAsStringAsync();
        Assert.Contains("Schedule_MarketDocument", xmlText);

        // 4. Test Multipart CSV upload creating v2 + Simulated Elia NACK triggering live SignalR Alert
        var alertBroadcaster = factory.Services.GetRequiredService<RealtimeAlertBroadcaster>();
        var mockElia = factory.Services.GetRequiredService<MockEliaB2BProcessor>();
        LiveAlertNotification? capturedAlert = null;
        alertBroadcaster.OnAlertPublished += a => capturedAlert = a;

        mockElia.ForcedNackReasonCode = "A59";
        mockElia.ForcedNackReasonText = "Simulated Gate Closure Rejection";

        var csvSb = new StringBuilder("Hour;Purchase_MWh\n");
        for (int h = 1; h <= 24; h++) csvSb.AppendLine($"{h};21,5");

        using var form = new MultipartFormDataContent();
        var fileBytes = new ByteArrayContent(Encoding.UTF8.GetBytes(csvSb.ToString()));
        fileBytes.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(fileBytes, "file", "update.csv");

        var uploadResp = await client.PostAsync($"/api/v1/purchases/upload?deliveryDate={deliveryDate:yyyy-MM-dd}&submitImmediately=true", form);
        Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);

        var v2Result = await uploadResp.Content.ReadFromJsonAsync<IngestPurchaseResult>();
        Assert.Equal(2, v2Result!.RevisionNumber);
        Assert.Equal(ScheduleStatus.RejectedNack, v2Result.Status);
        Assert.Equal("A59", v2Result.EliaReasonCode);

        // SignalR broadcaster must have fired an ELIA_NACK Critical alert!
        Assert.NotNull(capturedAlert);
        Assert.Equal("ELIA_NACK", capturedAlert!.Category);
        Assert.Equal(AlertSeverity.Critical, capturedAlert.Severity);
    }

    [Fact]
    public async Task OperatorLogin_Sets_Cookie_And_Renders_Protected_Blazor_Dashboard()
    {
        using var factory = new EliaWebAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var loginForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "operator",
            ["password"] = "Elia2026!",
            ["returnUrl"] = "/"
        });

        var loginResp = await client.PostAsync("/auth/login", loginForm);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.Contains(loginResp.Headers.GetValues("Set-Cookie"), c => c.Contains("EliaNomination.Operator"));

        // Follow redirect with auth cookie
        string cookieHeader = string.Join("; ", loginResp.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        using var dashReq = new HttpRequestMessage(HttpMethod.Get, "/");
        dashReq.Headers.Add("Cookie", cookieHeader);

        var dashResp = await client.SendAsync(dashReq);
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        string html = await dashResp.Content.ReadAsStringAsync();
        Assert.Contains("Offtake Nomination Portfolio", html);

        // Verify all other Blazor pages render cleanly without runtime or DB translation errors
        foreach (var route in new[] { "/import", "/audit", "/settings" })
        {
            using var pageReq = new HttpRequestMessage(HttpMethod.Get, route);
            pageReq.Headers.Add("Cookie", cookieHeader);
            var pageResp = await client.SendAsync(pageReq);
            Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        }

        // Verify GateClosureWatchdogWorker evaluation cycle runs cleanly against the database
        var scopeFactory = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var leaseMgr = factory.Services.GetRequiredService<IDistributedLeaseManager>();
        var alertBroadcaster = factory.Services.GetRequiredService<IAlertBroadcaster>();
        var cfg = factory.Services.GetRequiredService<IConfiguration>();
        var tp = factory.Services.GetRequiredService<TimeProvider>();
        var log = factory.Services.GetRequiredService<ILogger<EliaNomination.Infrastructure.Workers.GateClosureWatchdogWorker>>();

        var watchdog = new EliaNomination.Infrastructure.Workers.GateClosureWatchdogWorker(
            scopeFactory, leaseMgr, alertBroadcaster, cfg, tp, log);
        await watchdog.RunEvaluationCycleAsync();
    }
}
