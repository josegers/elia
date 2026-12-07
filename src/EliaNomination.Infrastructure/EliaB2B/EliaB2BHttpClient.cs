using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Enums;
using EliaNomination.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EliaNomination.Infrastructure.EliaB2B;

public sealed class EliaB2BHttpClient(
    HttpClient httpClient,
    IEliaXmlService xmlService,
    IOptions<EliaB2BOptions> options,
    TimeProvider timeProvider,
    ILogger<EliaB2BHttpClient> logger) : IEliaB2BClient
{
    public const string HttpClientName = "EliaB2BClient";

    public async Task<EliaB2BSubmissionOutcome> SubmitScheduleXmlAsync(
        string documentMrid,
        string scheduleXml,
        CancellationToken ct = default)
    {
        var opts = options.Value;
        string sha256 = DatabaseInitializer.ComputeSha256Hex(scheduleXml);
        var sw = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, opts.EndpointUrl)
            {
                Content = new StringContent(scheduleXml, Encoding.UTF8, "application/xml")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
            request.Headers.Add("X-Elia-Document-Mrid", documentMrid);
            request.Headers.Add("X-Elia-Environment", opts.Environment.ToString());

            using var response = await httpClient.SendAsync(request, ct);
            string responseBody = await response.Content.ReadAsStringAsync(ct);
            sw.Stop();

            int statusCode = (int)response.StatusCode;

            // Elia returns an Acknowledgement_MarketDocument XML body on 200 OK or 400/422 business rejection
            if (!string.IsNullOrWhiteSpace(responseBody) && responseBody.TrimStart().StartsWith('<'))
            {
                var ack = xmlService.ParseAndValidateAcknowledgement(responseBody);
                logger.LogInformation(
                    "Elia B2B response for {DocumentMrid}: HTTP {StatusCode}, Accepted={Accepted}, Code={Code}, Latency={Ms}ms",
                    documentMrid, statusCode, ack.IsAccepted, ack.ReasonCode, sw.ElapsedMilliseconds);

                return new EliaB2BSubmissionOutcome(
                    IsAccepted: ack.IsAccepted,
                    IsTransportError: false,
                    HttpStatusCode: statusCode,
                    ReasonCode: ack.ReasonCode,
                    ReasonText: ack.ReasonText,
                    OutboundXml: scheduleXml,
                    OutboundSha256: sha256,
                    InboundXml: responseBody,
                    DurationMs: sw.ElapsedMilliseconds);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new EliaB2BSubmissionOutcome(
                    IsAccepted: false,
                    IsTransportError: true,
                    HttpStatusCode: statusCode,
                    ReasonCode: $"HTTP_{statusCode}",
                    ReasonText: $"Unexpected non-XML error from Elia B2B endpoint (HTTP {statusCode}): {Truncate(responseBody, 300)}",
                    OutboundXml: scheduleXml,
                    OutboundSha256: sha256,
                    InboundXml: responseBody,
                    DurationMs: sw.ElapsedMilliseconds);
            }

            return new EliaB2BSubmissionOutcome(
                IsAccepted: true,
                IsTransportError: false,
                HttpStatusCode: statusCode,
                ReasonCode: "A01",
                ReasonText: "Accepted (HTTP 2xx without body)",
                OutboundXml: scheduleXml,
                OutboundSha256: sha256,
                InboundXml: responseBody,
                DurationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger.LogError(ex, "Transport/validation error submitting {DocumentMrid} to Elia B2B ({Endpoint})", documentMrid, opts.EndpointUrl);
            return new EliaB2BSubmissionOutcome(
                IsAccepted: false,
                IsTransportError: true,
                HttpStatusCode: null,
                ReasonCode: "TRANSPORT_ERR",
                ReasonText: ex.Message,
                OutboundXml: scheduleXml,
                OutboundSha256: sha256,
                InboundXml: null,
                DurationMs: sw.ElapsedMilliseconds);
        }
    }

    public CertificateHealthStatus GetClientCertificateHealth()
    {
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.ClientCertificatePfxPath))
        {
            var sev = opts.Environment == B2BEnvironment.Mock ? AlertSeverity.Info : AlertSeverity.Critical;
            string msg = opts.Environment == B2BEnvironment.Mock
                ? "Mock B2B mode active (no mTLS client PFX required)"
                : "CRITICAL: No mTLS client certificate configured for live Elia B2B environment!";
            return new CertificateHealthStatus(false, null, null, null, null, sev, msg);
        }

        if (!File.Exists(opts.ClientCertificatePfxPath))
        {
            return new CertificateHealthStatus(
                false, null, null, null, null, AlertSeverity.Critical,
                $"mTLS PFX certificate not found at '{opts.ClientCertificatePfxPath}'.");
        }

        try
        {
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(
                opts.ClientCertificatePfxPath,
                opts.ClientCertificatePassword);

            var notAfterUtc = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            int daysLeft = (int)Math.Floor((notAfterUtc - timeProvider.GetUtcNow()).TotalDays);

            var severity = daysLeft switch
            {
                <= 7 => AlertSeverity.Critical,
                var d when d <= opts.CertExpiryWarningDays => AlertSeverity.Warning,
                _ => AlertSeverity.Info
            };

            string status = daysLeft < 0
                ? $"EXPIRED {-daysLeft} days ago ({notAfterUtc:yyyy-MM-dd})"
                : $"Valid ({daysLeft} days remaining, expires {notAfterUtc:yyyy-MM-dd})";

            return new CertificateHealthStatus(
                true,
                cert.Subject,
                cert.Thumbprint,
                notAfterUtc,
                daysLeft,
                severity,
                status);
        }
        catch (Exception ex)
        {
            return new CertificateHealthStatus(
                false, null, null, null, null, AlertSeverity.Critical,
                $"Failed to load mTLS PFX certificate: {ex.Message}");
        }
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max] + "...");
}
