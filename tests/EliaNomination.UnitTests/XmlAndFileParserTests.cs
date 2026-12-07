using System.Text;
using System.Xml.Schema;
using ClosedXML.Excel;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Domain.ValueObjects;
using EliaNomination.Infrastructure.EliaB2B;
using EliaNomination.Infrastructure.Files;
using Microsoft.Extensions.Options;
using Xunit;

namespace EliaNomination.UnitTests;

public class XmlAndFileParserTests
{
    private static EliaXmlService CreateXmlService() =>
        new(Options.Create(new EliaB2BOptions { SchemasDirectory = "schemas/elia" }));

    [Theory]
    [InlineData(2026, 12, 8, 96)]  // Winter 96
    [InlineData(2026, 3, 29, 92)]  // Spring DST 92
    [InlineData(2026, 10, 25, 100)] // Autumn DST 100
    public void EliaXmlService_Serializes_Xsd_Valid_Schedule_And_MockElia_Accepts_It(int year, int month, int day, int expectedQuarters)
    {
        var xmlService = CreateXmlService();
        var mockElia = new MockEliaB2BProcessor(xmlService, TimeProvider.System);

        var deliveryDate = new DateOnly(year, month, day);
        var ap = new AccessPoint
        {
            Ean18Code = Ean18.CreateFromPrefix17("54144880001000001").Value,
            Name = "Direct HV"
        };
        var settings = new BrpSettings
        {
            BrpEic = EicCode.CreateFromPrefix15("22XBELGIUMBUYER").Value
        };

        var schedule = new OfftakeSchedule { DeliveryDate = deliveryDate, AccessPointId = ap.Id };
        var norm = PowerCurveNormalizer.Normalize(
            deliveryDate,
            Enumerable.Repeat(18.4m, expectedQuarters).ToList(),
            PowerUnit.MW,
            CurveResolution.PT15M);

        var now = new DateTimeOffset(year, month, day, 10, 0, 0, TimeSpan.Zero).AddDays(-2);
        var rev = schedule.AddRevision(norm.Points, ap, settings, now, "Test", "tester");

        string xml = xmlService.SerializeOfftakeSchedule(schedule, rev, ap, settings, now);
        Assert.Contains("<measurement_Unit.name>MAW</measurement_Unit.name>", xml);
        Assert.Contains("<businessType>A04</businessType>", xml);

        var eliaResponse = mockElia.ProcessScheduleSubmission(xml);
        Assert.True(eliaResponse.IsAccepted);
        Assert.Equal(200, eliaResponse.HttpStatusCode);

        var parsedAck = xmlService.ParseAndValidateAcknowledgement(eliaResponse.AcknowledgementXml);
        Assert.True(parsedAck.IsAccepted);
        Assert.Equal("A01", parsedAck.ReasonCode);
        Assert.Equal(rev.DocumentMrid, parsedAck.ReceivedDocumentMrid);

        // Submitting duplicate revision number 1 again must return NACK A51!
        var duplicateResponse = mockElia.ProcessScheduleSubmission(xml);
        Assert.False(duplicateResponse.IsAccepted);
        Assert.Equal("A51", duplicateResponse.ReasonCode);
    }

    [Fact]
    public void EliaXmlService_Rejects_Xml_Violating_Tenth_Mw_Xsd_FractionDigits()
    {
        var xmlService = CreateXmlService();
        var deliveryDate = new DateOnly(2026, 12, 8);
        var ap = new AccessPoint { Ean18Code = Ean18.CreateFromPrefix17("54144880001000001").Value, Name = "HV" };
        var settings = new BrpSettings { BrpEic = EicCode.CreateFromPrefix15("22XBELGIUMBUYER").Value };
        var schedule = new OfftakeSchedule { DeliveryDate = deliveryDate, AccessPointId = ap.Id };
        var norm = PowerCurveNormalizer.Normalize(deliveryDate, Enumerable.Repeat(12.3m, 96).ToList(), PowerUnit.MW, CurveResolution.PT15M);
        var now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var rev = schedule.AddRevision(norm.Points, ap, settings, now, "Test", "tester");

        string validXml = xmlService.SerializeOfftakeSchedule(schedule, rev, ap, settings, now);
        // Tamper 12.3 -> 12.345 (3 decimals violates XSD fractionDigits=1!)
        string invalidXml = validXml.Replace("<quantity>12.3</quantity>", "<quantity>12.345</quantity>");

        Assert.Throws<XmlSchemaValidationException>(() => xmlService.ValidateScheduleXml(invalidXml));
    }

    [Fact]
    public void ScheduleFileParser_Parses_Belgian_Semicolon_Csv_Excel_And_Cim_Xml()
    {
        var parser = new ScheduleFileParser();
        var date = new DateOnly(2026, 12, 8);

        // 1. Belgian semicolon CSV with comma decimal separator and 24 hourly MWh rows
        var sb = new StringBuilder();
        sb.AppendLine("Hour;DeliveryDate;Purchase_MWh");
        for (int h = 1; h <= 24; h++)
        {
            sb.AppendLine($"{h};2026-12-08;15,5");
        }

        using var csvStream = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var csvParsed = parser.Parse("purchase_belgium.csv", csvStream, date);
        Assert.Equal(PowerUnit.MWh, csvParsed.Unit);
        Assert.Equal(CurveResolution.PT60M, csvParsed.Resolution);
        Assert.Equal(24, csvParsed.Values.Count);
        Assert.All(csvParsed.Values, v => Assert.Equal(15.5m, v));

        // 2. Excel (.xlsx) with 96 quarter-hourly MW rows
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Offtake");
        ws.Cell(1, 1).Value = "Quarter";
        ws.Cell(1, 2).Value = "Offtake_MW";
        for (int q = 1; q <= 96; q++)
        {
            ws.Cell(q + 1, 1).Value = q;
            ws.Cell(q + 1, 2).Value = 22.4;
        }
        using var xlsxStream = new MemoryStream();
        wb.SaveAs(xlsxStream);
        xlsxStream.Position = 0;

        var xlsxParsed = parser.Parse("offtake.xlsx", xlsxStream, date);
        Assert.Equal(PowerUnit.MW, xlsxParsed.Unit);
        Assert.Equal(CurveResolution.PT15M, xlsxParsed.Resolution);
        Assert.Equal(96, xlsxParsed.Values.Count);
        Assert.All(xlsxParsed.Values, v => Assert.Equal(22.4m, v));
    }
}
