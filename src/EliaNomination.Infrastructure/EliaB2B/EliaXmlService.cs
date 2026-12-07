using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using Microsoft.Extensions.Options;

namespace EliaNomination.Infrastructure.EliaB2B;

public sealed class EliaXmlService : IEliaXmlService
{
    public const string ScheduleNamespace = "urn:iec62325.351:tc57wg16:451-2:scheduledocument:5:1";
    public const string AckNamespace = "urn:iec62325.351:tc57wg16:451-1:acknowledgementdocument:7:0";

    private readonly XmlSchemaSet _schemaSet;

    public EliaXmlService(IOptions<EliaB2BOptions> options)
    {
        _schemaSet = LoadSchemas(options.Value.SchemasDirectory);
    }

    private static XmlSchemaSet LoadSchemas(string configuredDir)
    {
        var candidates = new[]
        {
            configuredDir,
            Path.Combine(AppContext.BaseDirectory, configuredDir),
            Path.Combine(AppContext.BaseDirectory, "schemas", "elia"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "schemas", "elia"))
        };

        var dir = candidates.FirstOrDefault(Directory.Exists)
            ?? throw new DirectoryNotFoundException($"Could not locate Elia XSD directory (checked '{configuredDir}' and output directory).");

        var set = new XmlSchemaSet();
        foreach (var xsdFile in Directory.GetFiles(dir, "*.xsd", SearchOption.AllDirectories))
        {
            using var reader = XmlReader.Create(xsdFile);
            set.Add(null, reader);
        }
        set.Compile();
        return set;
    }

    public string SerializeOfftakeSchedule(
        OfftakeSchedule schedule,
        OfftakeScheduleRevision revision,
        AccessPoint accessPoint,
        BrpSettings settings,
        DateTimeOffset createdAtUtc)
    {
        var window = DeliveryDayCalendar.GetDeliveryWindow(schedule.DeliveryDate);
        string startIso = $"{window.UtcStart.UtcDateTime:yyyy-MM-dd'T'HH:mm'Z'}";
        string endIso = $"{window.UtcEnd.UtcDateTime:yyyy-MM-dd'T'HH:mm'Z'}";
        string createdIso = $"{createdAtUtc.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}";
        string processType = revision.Timeframe == NominationTimeframe.DayAhead ? "A01" : "A02";

        XNamespace ns = ScheduleNamespace;
        var orderedPoints = revision.Points.OrderBy(p => p.Position).ToList();

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "Schedule_MarketDocument",
                new XElement(ns + "mRID", revision.DocumentMrid),
                new XElement(ns + "revisionNumber", revision.RevisionNumber.ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "type", "A01"),
                new XElement(ns + "process.processType", processType),
                new XElement(ns + "process.classificationType", "A01"),
                new XElement(ns + "sender_MarketParticipant.mRID",
                    new XAttribute("codingScheme", "A01"),
                    settings.BrpEic),
                new XElement(ns + "sender_MarketParticipant.marketRole.type", "A08"),
                new XElement(ns + "receiver_MarketParticipant.mRID",
                    new XAttribute("codingScheme", "A01"),
                    settings.EliaReceiverEic),
                new XElement(ns + "receiver_MarketParticipant.marketRole.type", "A04"),
                new XElement(ns + "createdDateTime", createdIso),
                new XElement(ns + "schedule_Time_Period.timeInterval",
                    new XElement(ns + "start", startIso),
                    new XElement(ns + "end", endIso)),
                new XElement(ns + "domain.mRID",
                    new XAttribute("codingScheme", "A01"),
                    settings.ControlAreaEic),
                new XElement(ns + "TimeSeries",
                    new XElement(ns + "mRID", "TS-OFFTAKE-1"),
                    new XElement(ns + "businessType", "A04"), // A04 = Consumption / Offtake
                    new XElement(ns + "product", "8716867000016"), // Active Power
                    new XElement(ns + "objectAggregation", "A02"), // Metering / Access Point
                    new XElement(ns + "out_Domain.mRID",
                        new XAttribute("codingScheme", "A01"),
                        settings.ControlAreaEic),
                    new XElement(ns + "out_MarketParticipant.mRID",
                        new XAttribute("codingScheme", "A01"),
                        settings.BrpEic),
                    new XElement(ns + "marketEvaluationPoint.mRID",
                        new XAttribute("codingScheme", "A10"), // GS1 EAN-18
                        accessPoint.Ean18Code),
                    new XElement(ns + "measurement_Unit.name", "MAW"),
                    new XElement(ns + "curveType", "A01"),
                    new XElement(ns + "Period",
                        new XElement(ns + "timeInterval",
                            new XElement(ns + "start", startIso),
                            new XElement(ns + "end", endIso)),
                        new XElement(ns + "resolution", "PT15M"),
                        orderedPoints.Select(pt =>
                            new XElement(ns + "Point",
                                new XElement(ns + "position", pt.Position.ToString(CultureInfo.InvariantCulture)),
                                new XElement(ns + "quantity", pt.NominatedMw.ToString("0.0", CultureInfo.InvariantCulture))))))));

        string xml = ToUtf8XmlString(doc);
        ValidateXmlAgainstSchemas(xml, ScheduleNamespace);
        return xml;
    }

    public void ValidateScheduleXml(string xml) =>
        ValidateXmlAgainstSchemas(xml, ScheduleNamespace);

    public string BuildAcknowledgementXml(
        string receivedMrid,
        int receivedRevision,
        string receiverBrpEic,
        bool isAccepted,
        string reasonCode,
        string reasonText,
        DateTimeOffset createdAtUtc)
    {
        XNamespace ns = AckNamespace;
        string ackId = $"ACK-{Guid.NewGuid().ToString("N")[..12].ToUpperInvariant()}";

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "Acknowledgement_MarketDocument",
                new XElement(ns + "mRID", ackId),
                new XElement(ns + "createdDateTime", $"{createdAtUtc.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}"),
                new XElement(ns + "sender_MarketParticipant.mRID",
                    new XAttribute("codingScheme", "A01"),
                    "10X1001A1001A094"),
                new XElement(ns + "sender_MarketParticipant.marketRole.type", "A04"),
                new XElement(ns + "receiver_MarketParticipant.mRID",
                    new XAttribute("codingScheme", "A01"),
                    receiverBrpEic),
                new XElement(ns + "receiver_MarketParticipant.marketRole.type", "A08"),
                new XElement(ns + "received_MarketDocument.mRID", receivedMrid),
                new XElement(ns + "received_MarketDocument.revisionNumber", receivedRevision.ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "received_MarketDocument.type", "A01"),
                new XElement(ns + "Reason",
                    new XElement(ns + "code", reasonCode),
                    new XElement(ns + "text", reasonText))));

        string xml = ToUtf8XmlString(doc);
        ValidateXmlAgainstSchemas(xml, AckNamespace);
        return xml;
    }

    public EliaAckParseResult ParseAndValidateAcknowledgement(string ackXml)
    {
        ValidateXmlAgainstSchemas(ackXml, AckNamespace);

        var doc = XDocument.Parse(ackXml);
        var root = doc.Root ?? throw new XmlException("Empty acknowledgement XML document.");
        XNamespace ns = root.Name.Namespace;

        string ackMrid = root.Element(ns + "mRID")?.Value ?? string.Empty;
        string recvMrid = root.Element(ns + "received_MarketDocument.mRID")?.Value ?? string.Empty;
        int recvRev = int.Parse(root.Element(ns + "received_MarketDocument.revisionNumber")?.Value ?? "1", CultureInfo.InvariantCulture);

        var reasons = root.Elements(ns + "Reason").ToList();
        string firstCode = reasons.FirstOrDefault()?.Element(ns + "code")?.Value ?? "A02";
        string combinedText = string.Join("; ", reasons
            .Select(r => r.Element(ns + "text")?.Value)
            .Where(t => !string.IsNullOrWhiteSpace(t)));

        // In ENTSO-E CIM, A01 = Message fully accepted
        bool accepted = string.Equals(firstCode, "A01", StringComparison.OrdinalIgnoreCase);

        return new EliaAckParseResult(ackMrid, recvMrid, recvRev, accepted, firstCode, combinedText);
    }

    public string ExportB2CPortalCsv(
        OfftakeSchedule schedule,
        OfftakeScheduleRevision revision,
        AccessPoint accessPoint,
        BrpSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DeliveryDate;Position;LocalIntervalCET;UtcStart;UtcEnd;BrpEic;AccessPointEan18;Timeframe;Revision;OfftakeMW");
        foreach (var pt in revision.Points.OrderBy(p => p.Position))
        {
            sb.Append(schedule.DeliveryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(';')
              .Append(pt.Position.ToString(CultureInfo.InvariantCulture)).Append(';')
              .Append(pt.LocalLabel).Append(';')
              .Append(pt.UtcStart.UtcDateTime.ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture)).Append(';')
              .Append(pt.UtcEnd.UtcDateTime.ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture)).Append(';')
              .Append(settings.BrpEic).Append(';')
              .Append(accessPoint.Ean18Code).Append(';')
              .Append(revision.Timeframe).Append(';')
              .Append(revision.RevisionNumber.ToString(CultureInfo.InvariantCulture)).Append(';')
              .AppendLine(pt.NominatedMw.ToString("0.0", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private void ValidateXmlAgainstSchemas(string xml, string expectedRootNamespace)
    {
        var errors = new List<string>();
        var readerSettings = new XmlReaderSettings
        {
            ValidationType = ValidationType.Schema,
            Schemas = _schemaSet,
            DtdProcessing = DtdProcessing.Prohibit
        };
        readerSettings.ValidationFlags |= XmlSchemaValidationFlags.ReportValidationWarnings;
        readerSettings.ValidationEventHandler += (_, args) =>
        {
            if (args.Severity == XmlSeverityType.Error)
            {
                errors.Add($"Line {args.Exception?.LineNumber}: {args.Message}");
            }
        };

        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, readerSettings);
        string? rootNs = null;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && rootNs is null)
            {
                rootNs = reader.NamespaceURI;
            }
        }

        if (!string.Equals(rootNs, expectedRootNamespace, StringComparison.Ordinal))
        {
            throw new XmlSchemaValidationException(
                $"Unexpected XML root namespace '{rootNs}'. Expected '{expectedRootNamespace}'.");
        }

        if (errors.Count > 0)
        {
            throw new XmlSchemaValidationException(
                $"XSD schema validation failed: {string.Join(" | ", errors)}");
        }
    }

    private static string ToUtf8XmlString(XDocument doc)
    {
        using var ms = new MemoryStream();
        var writerSettings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true
        };
        using (var writer = XmlWriter.Create(ms, writerSettings))
        {
            doc.Save(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
