using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using System.Xml.Schema;
using EliaNomination.Application.Abstractions;
using EliaNomination.Domain.Services;
using EliaNomination.Domain.ValueObjects;

namespace EliaNomination.Infrastructure.EliaB2B;

public sealed record MockEliaStoredNomination(
    string DocumentMrid,
    int RevisionNumber,
    string SenderBrpEic,
    string AccessPointEan,
    string TimeInterval,
    string ProcessType,
    int PointCount,
    decimal TotalMwh,
    DateTimeOffset ReceivedAtUtc);

public sealed record MockEliaProcessResult(
    int HttpStatusCode,
    string AcknowledgementXml,
    bool IsAccepted,
    string ReasonCode,
    string ReasonText);

/// <summary>
/// Authentic simulator of Elia Belgium's B2B E-Nomination Scheduling Gateway.
/// Performs XSD validation, EIC/EAN checksum validation, DST 92/96/100 interval checks,
/// monotonic revision enforcement, and optional fault/NACK injection for testing.
/// </summary>
public sealed class MockEliaB2BProcessor(IEliaXmlService xmlService, TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, int> _highestRevisionByScheduleKey = new();
    private readonly ConcurrentQueue<MockEliaStoredNomination> _receivedNominations = new();

    public string? ForcedNackReasonCode { get; set; }
    public string? ForcedNackReasonText { get; set; }

    public IReadOnlyCollection<MockEliaStoredNomination> GetReceivedNominations() =>
        _receivedNominations.ToArray();

    public void ResetState()
    {
        _highestRevisionByScheduleKey.Clear();
        while (_receivedNominations.TryDequeue(out _)) { }
        ForcedNackReasonCode = null;
        ForcedNackReasonText = null;
    }

    public MockEliaProcessResult ProcessScheduleSubmission(string rawXml, string? forceNackHeader = null)
    {
        var nowUtc = timeProvider.GetUtcNow();
        string docMrid = "UNKNOWN";
        int revNum = 1;
        string senderEic = "10X1001A1001A094";

        try
        {
            // Pre-extract mRID/revision/sender if XML is well-formed so NACK references the document
            var preDoc = XDocument.Parse(rawXml);
            if (preDoc.Root is { } preRoot)
            {
                XNamespace preNs = preRoot.Name.Namespace;
                docMrid = preRoot.Element(preNs + "mRID")?.Value ?? docMrid;
                int.TryParse(preRoot.Element(preNs + "revisionNumber")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out revNum);
                if (revNum < 1) revNum = 1;
                senderEic = preRoot.Element(preNs + "sender_MarketParticipant.mRID")?.Value ?? senderEic;
            }

            // 1. Strict XSD schema validation
            xmlService.ValidateScheduleXml(rawXml);

            var doc = XDocument.Parse(rawXml);
            var root = doc.Root!;
            XNamespace ns = root.Name.Namespace;

            // 2. Check forced NACK simulation (header or mock control flag)
            string? activeForcedCode = !string.IsNullOrWhiteSpace(forceNackHeader) ? forceNackHeader : ForcedNackReasonCode;
            if (!string.IsNullOrWhiteSpace(activeForcedCode))
            {
                string forcedText = ForcedNackReasonText ?? $"Simulated Elia B2B rejection (forced reason code {activeForcedCode}).";
                string nackXml = xmlService.BuildAcknowledgementXml(docMrid, revNum, senderEic, false, activeForcedCode, forcedText, nowUtc);
                return new MockEliaProcessResult(422, nackXml, false, activeForcedCode, forcedText);
            }

            // 3. Validate EICs and Access Point EAN-18
            if (!EicCode.TryParse(senderEic, out _, out var eicErr))
            {
                return BuildNack(docMrid, revNum, "10X1001A1001A094", "A02", $"Invalid Sender BRP EIC: {eicErr}", nowUtc);
            }

            string domainEic = root.Element(ns + "domain.mRID")?.Value ?? string.Empty;
            if (!string.Equals(domainEic, EicCode.EliaControlArea, StringComparison.Ordinal))
            {
                return BuildNack(docMrid, revNum, senderEic, "A02", $"Domain EIC must be Elia Belgium ({EicCode.EliaControlArea}), got '{domainEic}'.", nowUtc);
            }

            var ts = root.Element(ns + "TimeSeries")!;
            string ean = ts.Element(ns + "marketEvaluationPoint.mRID")?.Value ?? string.Empty;
            if (!Ean18.TryParse(ean, out _, out var eanErr))
            {
                return BuildNack(docMrid, revNum, senderEic, "A02", $"Invalid Access Point EAN-18: {eanErr}", nowUtc);
            }

            // 4. Validate Brussels Delivery Window & 92/96/100 DST interval count
            var intervalElem = root.Element(ns + "schedule_Time_Period.timeInterval")!;
            string startStr = intervalElem.Element(ns + "start")?.Value ?? string.Empty;
            string endStr = intervalElem.Element(ns + "end")?.Value ?? string.Empty;
            string intervalKey = $"{startStr}/{endStr}";

            if (!DateTimeOffset.TryParse(startStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utcStart))
            {
                return BuildNack(docMrid, revNum, senderEic, "A02", $"Invalid interval start timestamp '{startStr}'.", nowUtc);
            }

            var localStart = DeliveryDayCalendar.ToBrusselsLocal(utcStart);
            var deliveryDate = DateOnly.FromDateTime(localStart.DateTime);
            var expectedWindow = DeliveryDayCalendar.GetDeliveryWindow(deliveryDate);

            var points = ts.Element(ns + "Period")!.Elements(ns + "Point").ToList();
            if (points.Count != expectedWindow.QuarterCount)
            {
                return BuildNack(docMrid, revNum, senderEic, "A54",
                    $"Expected {expectedWindow.QuarterCount} PT15M intervals for Belgian delivery date {deliveryDate:yyyy-MM-dd}, received {points.Count}.", nowUtc);
            }

            // 5. Enforce strictly increasing revisionNumber per (BRP, AccessPoint, TimeInterval)
            string scheduleKey = $"{senderEic}|{ean}|{intervalKey}";
            if (_highestRevisionByScheduleKey.TryGetValue(scheduleKey, out int highestRev) && revNum <= highestRev)
            {
                return BuildNack(docMrid, revNum, senderEic, "A51",
                    $"Revision number {revNum} must be strictly greater than previously accepted revision {highestRev}.", nowUtc);
            }

            _highestRevisionByScheduleKey[scheduleKey] = revNum;

            decimal totalMwh = points.Sum(p =>
                decimal.Parse(p.Element(ns + "quantity")!.Value, CultureInfo.InvariantCulture)) * 0.25m;
            string processType = root.Element(ns + "process.processType")?.Value ?? "A01";

            _receivedNominations.Enqueue(new MockEliaStoredNomination(
                docMrid, revNum, senderEic, ean, intervalKey, processType, points.Count, Math.Round(totalMwh, 3), nowUtc));

            string okText = $"Elia B2B E-Nomination accepted Offtake Schedule {docMrid} (rev {revNum}, {points.Count} quarters, {totalMwh:F2} MWh).";
            string ackXml = xmlService.BuildAcknowledgementXml(docMrid, revNum, senderEic, true, "A01", okText, nowUtc);
            return new MockEliaProcessResult(200, ackXml, true, "A01", okText);
        }
        catch (XmlSchemaValidationException xsdEx)
        {
            return BuildNack(docMrid, revNum, senderEic, "A02", $"Elia XSD Validation Error: {xsdEx.Message}", nowUtc);
        }
        catch (Exception ex)
        {
            return BuildNack(docMrid, revNum, senderEic, "A02", $"XML Parsing Error: {ex.Message}", nowUtc);
        }
    }

    private MockEliaProcessResult BuildNack(string docMrid, int revNum, string senderEic, string code, string text, DateTimeOffset nowUtc)
    {
        string safeEic = EicCode.TryParse(senderEic, out _, out _) ? senderEic : EicCode.EliaTsoParty;
        string nackXml = xmlService.BuildAcknowledgementXml(docMrid, Math.Max(1, revNum), safeEic, false, code, text, nowUtc);
        return new MockEliaProcessResult(422, nackXml, false, code, text);
    }
}
