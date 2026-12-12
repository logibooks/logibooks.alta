// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Logibooks.Alta.Database;
using Logibooks.Alta.DevTool;
using Microsoft.Data.SqlClient;

namespace Logibooks.Alta.Tests;

[TestFixture]
public sealed class DevToolTests
{
    [Test]
    public void DecideGroupsRepeatedXmlMembersWithoutBlockingUnrelatedSelection()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <AltaExpressCargoDeclaration>
            <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>A</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>A</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>B</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """);
        var time = NativeValues.DecisionAt("2026-12-10T12:00:00+03:00");
        var selected = IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 11, "B", null, time);
        Assert.That(selected.Updated, Is.EqualTo(1));
        Assert.That(selected.Selected, Is.EqualTo(1));
        var repeated = IndPostXml.ApplyDecision(selected.Xml, "CMR-42", "DEC-1", 10, "A", 2.5m, time);
        Assert.That(repeated.Updated, Is.EqualTo(1));
        Assert.That(repeated.Selected, Is.EqualTo(1));
        var shipments = XDocument.Parse(Encoding.UTF8.GetString(repeated.Xml)).Root!.Elements().ToArray();
        Assert.That(shipments.Take(2).All(s => s.Element("Design")!.Value == "10"), Is.True);
        Assert.That(shipments.Last().Element("Design")!.Value, Is.EqualTo("11"));
    }

    [Test]
    public void ScalarEditsPreserveCommentsAndProcessingInstructionsAndRepairRoundedWeight()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <AltaExpressCargoDeclaration><GoodsShipment_HouseShipment>
            <HouseWaybillDetails_PrDocumentNumber>00042</HouseWaybillDetails_PrDocumentNumber>
            <Design>9<!--keep--><?keep yes?></Design><TaxBase_DecisionDate>2026-12-09T08:30:00Z</TaxBase_DecisionDate>
            <UnifiedGrossWeightQuantity_GoodsQuantity>1.00000000000000000000000000001</UnifiedGrossWeightQuantity_GoodsQuantity>
            <UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>166</UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>
            </GoodsShipment_HouseShipment></AltaExpressCargoDeclaration>
            """);
        var result = IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 10, null, 1m,
            NativeValues.DecisionAt("2026-12-09T08:30:00Z"));
        var shipment = XDocument.Parse(Encoding.UTF8.GetString(result.Xml)).Root!.Element("GoodsShipment_HouseShipment")!;
        Assert.That(shipment.Element("Design")!.Value, Is.EqualTo("10"));
        Assert.That(shipment.Element("Design")!.Nodes().OfType<XComment>().Single().Value, Is.EqualTo("keep"));
        Assert.That(shipment.Element("Design")!.Nodes().OfType<XProcessingInstruction>().Single().Target, Is.EqualTo("keep"));
        Assert.That(shipment.Element("UnifiedGrossWeightQuantity_GoodsQuantity")!.Value, Is.EqualTo("1"));
        Assert.That(result.Updated, Is.EqualTo(1));
    }

    [TestCase("\u2003包裹42\u00a0", "包裹42")]
    [TestCase("00000000000000000000000000000000000000000000000042", "00000000000000000000000000000000000000000000000042")]
    public void DecideXmlParcelSelectorHasNoNativeColumnEncodingOrLengthLimit(string value, string expected) =>
        Assert.That(NativeValues.XmlParcelNumber(value), Is.EqualTo(expected));

    [Test]
    public void ConflictingXmlIdentifiersCannotChangeUnselectedShipments()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <AltaExpressCargoDeclaration>
            <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>A</HouseWaybillDetails_PrDocumentNumber><HouseWaybillDetails_PrDocumentNumber>B</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>B</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """);
        Assert.That(() => IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 10, "B", null,
            NativeValues.DecisionAt("2026-12-10T12:00:00Z")), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("HouseWaybillDetails_PrDocumentNumber").And.Message.Contains("exactly one"));
    }

    [Test]
    public void DecisionEditPreservesWholeLegacyDocumentAndOnlySelectedMember()
    {
        var source = """
            <?xml version="1.0" encoding="windows-1251"?>
            <?before keep?><!-- outside -->
            <AltaExpressCargoDeclaration xmlns="urn:alta" custom="preserved">
              <Unknown>Товар</Unknown>
              <GoodsShipment_HouseShipment extra="yes"><HouseWaybillDetails_PrDocumentNumber>00042</HouseWaybillDetails_PrDocumentNumber><Unknown>unchanged</Unknown></GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>00043</HouseWaybillDetails_PrDocumentNumber><Design>90-other</Design><TaxBase_DecisionDate>2026-12-09T08:30:00Z</TaxBase_DecisionDate></GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            <!-- after --><?after keep?>
            """;
        var legacy = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetBytes(source);
        var time = NativeValues.DecisionAt("2026-12-10T11:30:00.123+03:00");
        var changed = IndPostXml.ApplyDecision(legacy, "CMR-42", "DEC-1", 10, "00042", 2.5m, time);
        Assert.That(changed.Updated, Is.EqualTo(1));
        Assert.That(changed.Selected, Is.EqualTo(1));
        using var stream = new MemoryStream(changed.Xml);
        var document = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        XNamespace ns = "urn:alta";
        Assert.That(document.Declaration!.Encoding, Is.EqualTo("utf-8"));
        Assert.That(document.Nodes().OfType<XComment>().Select(c => c.Value), Is.EqualTo(new[] { " outside ", " after " }));
        Assert.That(document.Nodes().OfType<XProcessingInstruction>().Select(p => p.Target), Is.EqualTo(new[] { "before", "after" }));
        Assert.That(document.Root!.Element(ns + "Unknown")!.Value, Is.EqualTo("Товар"));
        var members = document.Root.Elements(ns + "GoodsShipment_HouseShipment").ToArray();
        Assert.That(members[0].Element(ns + "Design")!.Value, Is.EqualTo("10"));
        Assert.That(members[0].Element(ns + "TaxBase_DecisionDate")!.Value, Is.EqualTo(time.ToString("o")));
        Assert.That(members[0].Element(ns + "UnifiedGrossWeightQuantity_GoodsQuantity")!.Value, Is.EqualTo("2.5"));
        Assert.That(members[0].Element(ns + "UnifiedGrossWeightQuantity_MeasureUnitQualifierCode")!.Value, Is.EqualTo("166"));
        Assert.That(members[0].Attribute("extra")!.Value, Is.EqualTo("yes"));
        Assert.That(members[1].Element(ns + "Design")!.Value, Is.EqualTo("90-other"));
        var again = IndPostXml.ApplyDecision(changed.Xml, "CMR-42", "DEC-1", 10, "00042", 2.500m, time);
        Assert.That(again.Updated, Is.Zero);
        Assert.That(again.Xml, Is.SameAs(changed.Xml));
    }

    [Test]
    public void ExplicitNoOpPreservesDecisionLabelWeightAndOriginalBytes()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <AltaExpressCargoDeclaration><GoodsShipment_HouseShipment>
            <HouseWaybillDetails_PrDocumentNumber>00042</HouseWaybillDetails_PrDocumentNumber>
            <Design>10-release</Design><TaxBase_DecisionDate>2026-12-09T08:30:00Z</TaxBase_DecisionDate>
            <UnifiedGrossWeightQuantity_GoodsQuantity>1.25</UnifiedGrossWeightQuantity_GoodsQuantity>
            </GoodsShipment_HouseShipment></AltaExpressCargoDeclaration>
            """);
        var result = IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 10, null, null,
            NativeValues.DecisionAt("2026-12-09T08:30:00Z"));
        Assert.That(result.Updated, Is.Zero);
        Assert.That(result.Xml, Is.SameAs(xml));
        Assert.That(() => IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 10, "absent", null,
            NativeValues.DecisionAt("2026-12-09T08:30:00Z")), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("HouseWaybillDetails_PrDocumentNumber").And.Message.Contains("absent"));
    }

    [Test]
    public void EmptySavedDeclarationCannotBeReused() =>
        Assert.That(() => IndPostXml.ReadDeclarationMembers(Encoding.UTF8.GetBytes("<AltaExpressCargoDeclaration/>"), "CMR-42", "DEC-1"),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("GoodsShipment_HouseShipment").And.Message.Contains("CMR-42").And.Message.Contains("DEC-1"));

    [Test]
    public void InvalidSavedTimestampIdentifiesTheRecordAndSourceField() =>
        Assert.That(() => IndPostXml.ValidateDecisionAt(new Dictionary<string, string?> { ["00042"] = "invalid" },
            NativeValues.DecisionAt("2026-12-09T08:30:00Z"), "CMR-42", "DEC-1"),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("TaxBase_DecisionDate").And.Message.Contains("CMR-42")
                .And.Message.Contains("DEC-1").And.Message.Contains("00042"));

    [TestCase("2026-12-09T08:30:00Z")]
    [TestCase("2026-12-09T11:30:00.1234567+03:00")]
    [TestCase("2026-12-09T11:30:00-03:00")]
    public async Task DecisionAtIsWrittenToEveryShipmentAndValidatedOnReuse(string timestamp)
    {
        using var source = new MemoryStream(CoreBytes(false, "00042", "CMR-42", "2026-11-25"));
        var parcel = IndPostXml.ReadParcel(source, "CMR-42", "test");
        var decisionAt = NativeValues.DecisionAt(timestamp);
        var xml = IndPostXml.BuildDeclaration("CMR-42", "DEC-1", "40",
            [(Guid.NewGuid(), parcel), (Guid.NewGuid(), parcel with { Number = "00043" })], decisionAt);
        var members = IndPostXml.ReadDeclarationMembers(xml, "CMR-42", "DEC-1");
        IndPostXml.ValidateDecisionAt(members, decisionAt, "CMR-42", "DEC-1");
        IndPostXml.ValidateDecisionAt(members, null, "CMR-42", "DEC-1");
        Assert.That(() => IndPostXml.ValidateDecisionAt(members, decisionAt.AddMinutes(1), "CMR-42", "DEC-1"),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("TaxBase_DecisionDate"));
        var decided = IndPostXml.ApplyDecision(xml, "CMR-42", "DEC-1", 10, null, null, decisionAt);
        using var stream = new MemoryStream(decided.Xml);
        var parsed = await AltaDeclarationDocument.ReadAsync(stream, CancellationToken.None);
        Assert.That(parsed.Shipments.Values.SelectMany(matches => matches).All(shipment =>
            shipment.Shipment!.DecisionAt!.Value.EqualsExact(decisionAt)), Is.True);
    }

    [TestCase("")]
    [TestCase("2026-12-09")]
    [TestCase("2026-12-09T11:30:00")]
    [TestCase("2026-02-30T11:30:00Z")]
    [TestCase("2026-12-09T11:30:00+15:00")]
    public void DecisionAtRequiresAValidIsoTimestampWithOffset(string timestamp) =>
        Assert.That(() => NativeValues.DecisionAt(timestamp), Throws.TypeOf<InvalidDataException>().With.Message.Contains("--decision-at"));

    [Test]
    public void SavedMembershipUsesTrimmedOrdinalNumbersWithoutGuidReferences()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <AltaExpressCargoDeclaration xmlns="urn:alta">
              <GoodsShipment_HouseShipment><IndGid>wrong</IndGid><HouseWaybillDetails_PrDocumentNumber>&#x2003;000Ab c&#xA0;</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>000ab c</HouseWaybillDetails_PrDocumentNumber></GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """);
        var members = IndPostXml.ReadDeclarationMembers(xml, "CMR-42", "DEC-1");
        Assert.That(members.Keys, Is.EquivalentTo(new[] { "000Ab c", "000ab c" }));
        Assert.That(members.ContainsKey("Ab c"), Is.False);
        Assert.That(() => IndPostXml.ValidateDecisionAt(members, NativeValues.DecisionAt("2026-12-09T08:30:00Z"), "CMR-42", "DEC-1"),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("saved XML"));
    }

    [Test]
    public async Task MarkedDevelopmentDatabaseUsesSavedMembershipAfterReferencesChange()
    {
        var settings = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_DEVTOOL_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(settings))
            Assert.Ignore("Set LOGIBOOKS_ALTA_DEVTOOL_SQL_TEST_CONNECTION to run the rollback-only DevTool SQL test against a marked development database.");
        await using var connection = new SqlConnection(settings);
        await connection.OpenAsync();
        await DevelopmentDatabase.RequireMarkerAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var store = new DevelopmentStore(connection, transaction);
        var cmr = "TEST" + Guid.NewGuid().ToString("N")[..12];
        var dec = "TEST" + Guid.NewGuid().ToString("N")[..20];
        var laterDec = "TEST" + Guid.NewGuid().ToString("N")[..20];
        using var first = new MemoryStream(CoreBytes(false, "00042", cmr, "2026-11-25"));
        using var second = new MemoryStream(CoreBytes(false, "00043", cmr, "2026-11-25"));
        await store.ImportAsync(cmr, [IndPostXml.ReadParcel(first, cmr, "first"), IndPostXml.ReadParcel(second, cmr, "second")]);
        var time = NativeValues.DecisionAt("2026-12-09T08:30:00Z");
        var otherCmr = cmr.ToLowerInvariant();
        using var other = new MemoryStream(CoreBytes(false, "00042", otherCmr, "2026-11-25"));
        await store.ImportAsync(otherCmr, [IndPostXml.ReadParcel(other, otherCmr, "other CMR")]);
        await store.DeclareAsync(cmr, dec, "40", ["00042"], false, time);
        await using var change = new SqlCommand("UPDATE dbo.IndPostList SET REESTRGID='invalid' WHERE AVIANUM=@cmr;", connection, transaction);
        change.Parameters.AddWithValue("@cmr", cmr);
        await change.ExecuteNonQueryAsync();
        Assert.That(await store.DeclareAsync(cmr, dec, "40", ["00042"], false, time), Does.Contain("reused"));
        Assert.That(async () => await store.DeclareAsync(cmr, dec, "40", ["00042"], false, time.AddHours(1)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("TaxBase_DecisionDate"));
        Assert.That(await store.DecideAsync(cmr, dec, 11, null, null, time), Does.Contain("updated 1 of 1"));
        Assert.That(await store.DeclareAsync(cmr, laterDec, "40", [], false, time.AddHours(1)), Does.Contain("for 1 parcels"));
        Assert.That(async () => await store.DeclareAsync(cmr, laterDec + "x", "40", ["00042"], false),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("already linked"));
        var redeclared = "TEST" + Guid.NewGuid().ToString("N")[..20];
        Assert.That(await store.DeclareAsync(cmr, redeclared, "40", [], true, time.AddHours(2)), Does.Contain("for 2 parcels"));
        Assert.That(await store.DeclareAsync(cmr, dec, "40", ["00042"], false, time), Does.Contain("reused"));
        Assert.That(await store.DecideAsync(cmr, dec, 10, "00042", 2.5m, time), Does.Contain("updated 1 of 1"));
        await using var saved = new SqlCommand("SELECT d.BLOB FROM dbo.Docs d JOIN dbo.ExpressCargoDeclarationList e ON e.DOCGID=d.GID WHERE e.RegNum=@dec;", connection, transaction);
        saved.Parameters.AddWithValue("@dec", dec);
        var xml = (byte[])(await saved.ExecuteScalarAsync())!;
        IndPostXml.ValidateDecisionAt(IndPostXml.ReadDeclarationMembers(xml, cmr, dec), time, cmr, dec);
        await transaction.RollbackAsync();
    }

    [TestCase("0")]
    [TestCase("1")]
    [TestCase("01")]
    [TestCase("100")]
    [TestCase("32767")]
    public void ProcedurePreservesValidDigits(string value) =>
        Assert.That(NativeValues.Procedure(value), Is.EqualTo(value));

    [TestCase("")]
    [TestCase("-1")]
    [TestCase("+1")]
    [TestCase("1 ")]
    [TestCase("32768")]
    public void ProcedureRejectsInvalidValues(string value) =>
        Assert.That(() => NativeValues.Procedure(value), Throws.TypeOf<InvalidDataException>());

    [TestCase(false, "3")]
    [TestCase(true, "3")]
    [TestCase(false, "1.5")]
    public async Task CoreUtf8ExportProducesReadableIndPostAndOrderedDeclaration(bool withBom, string quantity)
    {
        using var source = new MemoryStream(CoreBytes(withBom, "00042", "CMR-42", "2026-11-25", quantity: quantity));
        var parcel = IndPostXml.ReadParcel(source, "CMR-42", "IndPost_00042.xml");
        using var stored = new MemoryStream(IndPostXml.Serialize(parcel.Document));
        var xml = XDocument.Load(stored);
        Assert.That(xml.Declaration?.Encoding, Is.EqualTo("utf-8"));
        Assert.That(xml.Root!.Elements("GOODS").First().Element("DESCR")!.Value, Is.EqualTo("Товар\rШК"));

        var parcelId = Guid.NewGuid();
        var generated = IndPostXml.BuildDeclaration("CMR-42", "10000000/251126/0000042", "40", [(parcelId, parcel)]);
        var decided = IndPostXml.ApplyDecision(generated, "CMR-42", "10000000/251126/0000042", 10, null, null,
            NativeValues.DecisionAt("2026-12-10T12:00:00+03:00"));
        using var declaration = new MemoryStream(decided.Xml);
        var shipments = await AltaDeclarationDocument.ReadAsync(declaration,
            CancellationToken.None);
        var shipment = shipments.Shipments["00042"].Single().Shipment!;
        Assert.Multiple(() =>
        {
            Assert.That(parcel.WeightKg, Is.EqualTo(1.25m));
            Assert.That(shipment.Number, Is.EqualTo("00042"));
            Assert.That(shipment.WeightKg, Is.EqualTo(1.25m));
            Assert.That(shipment.Goods!.Select(goods => goods.Description), Is.EqualTo(new[] { "Товар\rШК", "Другой товар" }));
            Assert.That(shipment.Goods!.Select(goods => goods.Quantity),
                Is.EqualTo(new[] { decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture), 1m }));
            Assert.That(shipment.Goods!.Select(goods => goods.TotalCost), Is.EqualTo(new[] { 7.35m, 1m }));
            Assert.That(shipment.Goods!.Select(goods => goods.TnVed), Is.EqualTo(new[] { "1234567890", null }));
        });
    }

    [Test]
    public void RepeatImportIgnoresExportTimeAndDetectsChangedLineTotal()
    {
        using var original = new MemoryStream(CoreBytes(false, "00042", "CMR-42", "2026-11-25"));
        using var reexport = new MemoryStream(CoreBytes(true, "00042", "CMR-42", "2026-11-26"));
        using var changed = new MemoryStream(CoreBytes(false, "00042", "CMR-42", "2026-11-26", "735.00"));
        var first = IndPostXml.ReadParcel(original, "CMR-42", "original");
        Assert.That(IndPostXml.Equivalent(first, IndPostXml.ReadParcel(reexport, "CMR-42", "reexport")), Is.True);
        Assert.That(IndPostXml.Equivalent(first, IndPostXml.ReadParcel(changed, "CMR-42", "changed")), Is.False);
    }

    [TestCase("00043", "CMR-42", true)]
    [TestCase("ABC", "CMR-42", true, "abc")]
    [TestCase("00042", "CMR-42", false)]
    [TestCase("00043", "CMR-OTHER", false)]
    public void ReadsNestedArchiveAndRejectsDuplicateOrMixedCmr(string secondNumber, string secondCmr, bool valid,
        string firstNumber = "00042")
    {
        var path = Path.Combine(Path.GetTempPath(), $"alta-{Guid.NewGuid():N}.zip");
        try
        {
            using (var file = File.Create(path))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var first = archive.CreateEntry("no-payment-73860/IndPost_00042.xml");
                using (var entry = first.Open())
                    entry.Write(CoreBytes(true, firstNumber, "CMR-42", "2026-11-25"));
                var second = archive.CreateEntry("no-payment-73860/second.xml");
                using (var entry = second.Open())
                    entry.Write(CoreBytes(false, secondNumber, secondCmr, "2026-11-25"));
            }
            if (valid)
                Assert.That(IndPostXml.ReadExport(path, "CMR-42").Select(parcel => parcel.Number),
                    Is.EqualTo(new[] { firstNumber, secondNumber }));
            else
                Assert.That(() => IndPostXml.ReadExport(path, "CMR-42"), Throws.TypeOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] CoreBytes(bool withBom, string number, string cmr, string time, string cost = "7.35",
        string quantity = "3")
    {
        var encoding = new UTF8Encoding(withBom);
        return [.. encoding.GetPreamble(), .. encoding.GetBytes($"""
            <?xml version="1.0" encoding="utf-16"?>
            <AltaIndPost time="{time}">
              <AVIANUM>{cmr}</AVIANUM><NUM>{number}</NUM><ALLWEIGHT>1.250</ALLWEIGHT>
              <GOODS><DESCR>Товар&#xD;ШК</DESCR><QTY>{quantity}</QTY><COST>{cost}</COST><TNVED>1234567890</TNVED></GOODS>
              <GOODS><DESCR>Другой товар</DESCR><QTY>1</QTY><COST>1.00</COST></GOODS>
            </AltaIndPost>
            """)];
    }
}
