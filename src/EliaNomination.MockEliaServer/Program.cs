using System.Text;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Infrastructure.EliaB2B;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<EliaB2BOptions>(builder.Configuration.GetSection(EliaB2BOptions.SectionName));
builder.Services.AddSingleton<IEliaXmlService, EliaXmlService>();
builder.Services.AddSingleton<MockEliaB2BProcessor>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "EliaNomination.MockEliaServer" }));

app.MapPost("/b2b/v1/schedules", async (HttpContext ctx, MockEliaB2BProcessor processor) =>
{
    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
    string xml = await reader.ReadToEndAsync(ctx.RequestAborted);
    string? forceNack = ctx.Request.Headers["X-Mock-Force-Nack"].FirstOrDefault();

    var result = processor.ProcessScheduleSubmission(xml, forceNack);
    return Results.Content(result.AcknowledgementXml, "application/xml", Encoding.UTF8, result.HttpStatusCode);
});

app.MapGet("/b2b/v1/received", (MockEliaB2BProcessor processor) =>
    Results.Ok(processor.GetReceivedNominations()));

app.MapPost("/b2b/v1/mock-control", (MockFaultCommand cmd, MockEliaB2BProcessor processor) =>
{
    if (cmd.Reset)
    {
        processor.ResetState();
        return Results.Ok(new { message = "Mock Elia B2B state reset." });
    }

    processor.ForcedNackReasonCode = cmd.ForceNackCode;
    processor.ForcedNackReasonText = cmd.ForceNackText;
    return Results.Ok(new
    {
        forcedNackCode = processor.ForcedNackReasonCode,
        forcedNackText = processor.ForcedNackReasonText
    });
});

app.Run();

public sealed record MockFaultCommand(string? ForceNackCode, string? ForceNackText, bool Reset = false);
public partial class MockEliaProgram;
