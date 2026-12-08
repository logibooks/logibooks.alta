// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Logibooks.Alta.Configuration;
using Logibooks.Alta.CoreApi;
using Logibooks.Alta.Database;
using Logibooks.Alta.Monitoring;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Logibooks.Alta.Tests;

[TestFixture]
public sealed class MonitoringTests
{
    [Test]
    public async Task RestoredAltaDatabaseResolvesGoodsForEveryRequestedShipment()
    {
        var path = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_SQL_TEST_CONFIG");
        var cmr = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_SQL_TEST_CMR");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(cmr))
            Assert.Ignore("Set LOGIBOOKS_ALTA_SQL_TEST_CONFIG and LOGIBOOKS_ALTA_SQL_TEST_CMR for a restored SQL sample with complete declaration goods.");

        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(path!));
        var database = settings.RootElement.GetProperty("Databases").GetProperty("Targets").EnumerateArray()
            .First(target => target.GetProperty("Name").GetString() == "reestr_1");
        var target = new RuntimeDatabaseTarget("reestr_1", database.GetProperty("ConnectionString").GetString()!);
        var start = Stopwatch.StartNew();
        var source = new AltaSqlSource();
        var result = await source.ReadAsync(target, [cmr!], CancellationToken.None);
        var snapshot = result.Registers.Single();
        var goodsCounts = result.DeclarationDetails.Values.SelectMany(details => details.Shipments.Values)
            .SelectMany(matches => matches).Select(shipment => shipment.Shipment?.Goods.Count ?? 0).ToArray();
        TestContext.WriteLine($"Read {snapshot.Declarations.Count} DECs and {snapshot.Parcels.Count} IndPost rows in {start.Elapsed.TotalSeconds:F1}s.");
        Assert.That(snapshot.Declarations, Is.Not.Empty);
        Assert.That(snapshot.Parcels, Is.Not.Empty);
        Assert.That(result.DeclarationDetails.Keys, Is.EquivalentTo(snapshot.Declarations.Values
            .Where(declaration => !string.IsNullOrWhiteSpace(declaration.Number)).Select(declaration => declaration.Id)));
        Assert.That(goodsCounts, Is.Not.Empty);
        Assert.That(goodsCounts.All(count => count > 0), Is.True);
    }

    [Test]
    public async Task SelectsGoodsAcrossRegistersAndOnlyReportsChangesAfterTheInitialPass()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var unchanged = Parcel("0002");
        var second = Parcel("0003");
        monitor.Put(Snapshot("CMR-1", first, unchanged), Snapshot("CMR-2", second));

        await monitor.PollAsync();
        Assert.That(monitor.Source.Lookups.Single(), Is.EquivalentTo(new[] { "0001", "0002", "0003" }));
        Assert.That(monitor.Submissions.Select(batch => batch.Assignments.Count), Is.EqualTo(new[] { 2, 1 }));

        await monitor.PollAsync();
        Assert.That(monitor.Source.Lookups, Has.Count.EqualTo(2));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));

        monitor.Put(Snapshot("CMR-1", first with { Decision = "90" }, unchanged), Snapshot("CMR-2", second));
        await monitor.PollAsync();
        var changed = monitor.Submissions.Last().Assignments.Single();
        Assert.That(changed.ParcelNumber, Is.EqualTo("0001"));
        Assert.That(changed.Decision.Code, Is.EqualTo(90));

        var newDec = Parcel("0004", Guid.NewGuid());
        monitor.Put(Snapshot("CMR-1", first with { Decision = "90" }, unchanged, newDec), Snapshot("CMR-2", second));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("0004"));
    }

    [TestCase(500)]
    [TestCase(501)]
    public async Task SubmitsAllParcelsFromOneDeclarationInOneRequest(int parcelCount)
    {
        using var monitor = new MonitoringFixture();
        var parcels = Enumerable.Range(1, parcelCount)
            .Select(index => Parcel(index.ToString("D4", CultureInfo.InvariantCulture))).ToArray();
        parcels[199] = parcels[199] with { Decision = "70" };
        parcels[200] = parcels[200] with { Decision = "90" };
        monitor.Put(Snapshot("CMR-1", parcels));
        var shipments = string.Concat(parcels.Select(parcel => ShipmentXml(parcel.Id, parcel.Number, ValidGoodsLine)));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{shipments}</AltaExpressCargoDeclaration>";

        await monitor.PollAsync();

        var batch = monitor.Submissions.Single();
        Assert.That(batch.Assignments.Select(item => item.ParcelNumber), Is.EqualTo(parcels.Select(parcel => parcel.Number)));
        Assert.That(batch.Assignments[199].Decision.Code, Is.EqualTo(70));
        Assert.That(batch.Assignments[200].Decision.Code, Is.EqualTo(90));
        Assert.That(monitor.Source.XmlReads, Is.EqualTo(new[] { MainDec }));

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Source.XmlReads, Is.EqualTo(new[] { MainDec, MainDec }));
    }

    [Test]
    public async Task SubmitsEachDeclarationSeparatelyWhenTheyShareARegistrationNumber()
    {
        const string registrationNumber = "SHARED-DEC";
        using var monitor = new MonitoringFixture();
        var secondDec = Guid.NewGuid();
        var laterDec = Guid.NewGuid();
        var first = Parcel("0001");
        var second = Parcel("0002", secondDec);
        var later = Parcel("0003", laterDec);
        foreach (var (id, parcel) in new[] { (MainDec, first), (secondDec, second), (laterDec, later) })
        {
            var shipment = ShipmentXml(parcel.Id, parcel.Number, ValidGoodsLine);
            monitor.Source.DeclarationXml[id] = $"<AltaExpressCargoDeclaration>{shipment}</AltaExpressCargoDeclaration>";
        }

        monitor.Put(SharedRegistrationSnapshot(first, second));
        await monitor.PollAsync();

        Assert.That(monitor.Source.XmlReads, Is.EquivalentTo(new[] { MainDec, secondDec }));
        Assert.That(monitor.Submissions.Select(batch => batch.DecCode), Is.EqualTo(new[] { registrationNumber, registrationNumber }));
        Assert.That(monitor.Submissions.Select(batch => batch.Assignments.Single().ParcelNumber),
            Is.EquivalentTo(new[] { first.Number, second.Number }));

        monitor.Put(SharedRegistrationSnapshot(first, second, later));
        await monitor.PollAsync();

        Assert.That(monitor.Source.XmlReads.Skip(2), Is.EquivalentTo(new[] { MainDec, secondDec, laterDec }));
        var laterBatch = monitor.Submissions.Skip(2).Single();
        Assert.That(laterBatch.DecCode, Is.EqualTo(registrationNumber));
        Assert.That(laterBatch.Assignments.Single().ParcelNumber, Is.EqualTo(later.Number));

        AltaRegisterSnapshot SharedRegistrationSnapshot(params AltaParcel[] parcels)
        {
            var snapshot = Snapshot("CMR-1", parcels);
            return snapshot with
            {
                Declarations = snapshot.Declarations.ToDictionary(pair => pair.Key,
                    pair => pair.Value with { Number = registrationNumber })
            };
        }
    }

    [Test]
    public async Task SameParcelNumberWithDifferentReferencesIsSubmittedForEachXmlDec()
    {
        using var monitor = new MonitoringFixture();
        var secondDec = Guid.NewGuid();
        monitor.Put(Snapshot("CMR-1", Parcel("0001"), Parcel("0001", secondDec)));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
        Assert.That(monitor.Submissions.All(batch => batch.Assignments.Single().ParcelNumber == "0001"), Is.True);
    }

    [Test]
    public async Task ExistingDecAndXmlChangesAloneDoNotQueueWork()
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        var snapshot = Snapshot("CMR-1", parcel);
        monitor.Put(snapshot);
        await monitor.PollAsync();

        var payments = new[] { new AltaPayment("customsFee", 12m, "RUB") };
        monitor.Source.Payments = payments;
        var editedDec = snapshot.Declarations[MainDec] with { Number = "edited" };
        var editedSnapshot = snapshot with { Declarations = new Dictionary<Guid, AltaDeclaration> { [MainDec] = editedDec } };
        monitor.Put(editedSnapshot);
        await monitor.PollAsync();
        Assert.That(monitor.Source.Lookups, Has.Count.EqualTo(2));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));

        monitor.Put(editedSnapshot with
        {
            Parcels = new Dictionary<Guid, AltaParcel> { [parcel.Id] = parcel with { WeightKg = 2m } }
        });
        await monitor.PollAsync();
        var assignment = monitor.Submissions.Last().Assignments.Single();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
        Assert.That(monitor.Submissions.Last().DecCode, Is.EqualTo(editedDec.Number));
        Assert.That(assignment.Payments, Is.EqualTo(payments));
        Assert.That(assignment.WeightKg, Is.EqualTo(2m));
    }

    [Test]
    public async Task ArrivalOfDecQueuesAnAlreadyKnownIndPostRow()
    {
        using var monitor = new MonitoringFixture();
        var snapshot = Snapshot("CMR-1", Parcel("0001"));
        monitor.Put(snapshot with { Declarations = new Dictionary<Guid, AltaDeclaration>() });
        await monitor.PollAsync();
        Assert.That(monitor.Source.Lookups, Is.Empty);
        Assert.That(monitor.Submissions, Is.Empty);

        monitor.Put(snapshot);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("0001"));
    }

    [TestCase(" LIST-DEC ", " DOC-DEC ", "LIST-DEC")]
    [TestCase(null, " DOC-DEC ", "DOC-DEC")]
    [TestCase("\t\u00a0", " DOC-DEC ", "DOC-DEC")]
    [TestCase(null, " \t", null)]
    public void DeclarationNumberUsesTheListRegistrationWithDocumentFallback(
        string? listRegNum, string? documentRegNum, string? expected) =>
        Assert.That(AltaSourceValues.ReadDeclarationNumber(listRegNum, documentRegNum), Is.EqualTo(expected));

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t")]
    public async Task MissingDeclarationNumberWarnsOnceAndKeepsRetriesWithoutBlockingLaterDeclarations(string? number)
    {
        using var monitor = new MonitoringFixture();
        var deferred = new[] { Parcel("0001"), Parcel("0002"), Parcel("0003") };
        var laterDec = Guid.NewGuid();
        var later = Parcel("0004", laterDec);
        var snapshot = Snapshot("CMR-1", [.. deferred, later]);
        var declarations = snapshot.Declarations.ToDictionary(pair => pair.Key, pair => pair.Value);
        declarations[MainDec] = declarations[MainDec] with { Number = number };
        snapshot = snapshot with { Declarations = declarations };
        monitor.Put(snapshot);

        await monitor.PollAsync();

        Assert.That(monitor.Submissions.Single().DecCode, Is.EqualTo(laterDec.ToString("N")));
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo(later.Number));
        var warning = monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message;
        Assert.That(warning, Does.Contain("CMR-1").And.Contain($"DOCGID {MainDec}")
            .And.Contain("Missing DEC number").And.Contain("ExpressCargoDeclarationList.RegNum and Docs.REGNUM")
            .And.Contain("parcel count unknown"));

        await monitor.PollAsync();
        Assert.That(monitor.Logger.Entries.Count(entry => entry.Level == LogLevel.Warning), Is.EqualTo(1));

        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Logger.Entries.Count(entry => entry.Level == LogLevel.Warning), Is.EqualTo(2));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));

        declarations[MainDec] = declarations[MainDec] with { Number = "RECOVERED-DEC" };
        monitor.Put(snapshot);
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(2);
        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
        Assert.That(monitor.Submissions.Last().DecCode, Is.EqualTo("RECOVERED-DEC"));
        Assert.That(monitor.Submissions.Last().Assignments.Select(item => item.ParcelNumber),
            Is.EqualTo(deferred.Select(parcel => parcel.Number)));
        Assert.That(monitor.Logger.Entries.Count(entry => entry.Level == LogLevel.Warning), Is.EqualTo(2));
    }

    [Test]
    public async Task MissingDeclarationNumbersWarnSeparatelyWithoutXmlReadsOrInferredCounts()
    {
        using var monitor = new MonitoringFixture();
        var secondDec = Guid.NewGuid();
        var snapshot = Snapshot("CMR-1", Parcel("0001"), Parcel("0002"), Parcel("0003", secondDec));
        monitor.Put(snapshot with
        {
            Declarations = snapshot.Declarations.ToDictionary(pair => pair.Key, pair => pair.Value with { Number = null })
        });

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        var warnings = monitor.Logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.That(warnings, Has.Length.EqualTo(2));
        Assert.That(warnings.Single(entry => entry.Message.Contains(MainDec.ToString())).Message,
            Does.Contain("CMR-1").And.Contain("parcel count unknown"));
        Assert.That(warnings.Single(entry => entry.Message.Contains(secondDec.ToString())).Message,
            Does.Contain("CMR-1").And.Contain("parcel count unknown"));
    }

    [TestCase("DEC-1", null, "Missing customs procedure in ExpressCargoDeclarationList.CustomsModeCode")]
    [TestCase("DEC-1", "invalid", "Invalid customs procedure in ExpressCargoDeclarationList.CustomsModeCode")]
    public async Task InvalidDeclarationFieldsDeferTheAssignmentWithASpecificWarning(
        string? number, string? procedure, string reason)
    {
        using var monitor = new MonitoringFixture();
        var snapshot = Snapshot("CMR-1", Parcel("0001"));
        monitor.Put(snapshot with
        {
            Declarations = new Dictionary<Guid, AltaDeclaration> { [MainDec] = new(MainDec, number, procedure) }
        });

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        var warning = monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message;
        Assert.That(warning, Does.StartWith("Deferred Alta Alta / CMR-1 /")
            .And.Contain(reason).And.Contain(MainDec.ToString()));
    }

    [TestCase(null, "Missing")]
    [TestCase("0", "Invalid")]
    public async Task DeferredSnapshotIdentifiesTheDecisionField(string? decision, string problem)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001") with { Decision = decision };
        monitor.Put(Snapshot("CMR-1", parcel));

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        Assert.That(monitor.Logger.Entries.Any(entry => entry.Level == LogLevel.Warning &&
            entry.Message.Contains($"{problem} customs decision code in IndPostList.DECISION for IndPost {parcel.Id}")), Is.True);
    }

    private const string ValidGoodsLine = """
        <GoodsItemDetails>
          <GoodsDescription>Goods</GoodsDescription>
          <SupplementaryQuantity_GoodsQuantity>1</SupplementaryQuantity_GoodsQuantity>
          <CAValueAmount><CurrencyQuantity>5.00</CurrencyQuantity></CAValueAmount>
        </GoodsItemDetails>
        """;

    [TestCase(0, "", "Missing GoodsShipment_HouseShipment elements")]
    [TestCase(1, "", "Missing GoodsShipment_HouseShipment/GoodsItemDetails")]
    [TestCase(1, "<CustomsPaymentDetails><PaymentModeCode>1010</PaymentModeCode></CustomsPaymentDetails>",
        "Missing CustomsPaymentDetails #1/PaymentAmount")]
    [TestCase(2, ValidGoodsLine, "Multiple GoodsShipment_HouseShipment elements have the same HouseWaybillDetails_PrDocumentNumber and IndGid")]
    public async Task DeferredShipmentWarningIdentifiesTheElement(int shipmentCount, string details, string reason)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", parcel));
        var shipment = ShipmentXml(parcel.Id, parcel.Number, details);
        var shipments = string.Concat(Enumerable.Repeat(shipment, shipmentCount));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{shipments}</AltaExpressCargoDeclaration>";

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        var warning = monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message;
        Assert.That(warning, Does.StartWith("Deferred Alta Alta / CMR-1 /")
            .And.Contain(reason).And.Contain(MainDec.ToString()));
    }

    [TestCase(null, "Missing GoodsShipment_HouseShipment #1/HouseWaybillDetails_PrDocumentNumber")]
    [TestCase(" ", "Missing GoodsShipment_HouseShipment #1/HouseWaybillDetails_PrDocumentNumber")]
    [TestCase("0001.", "has no matching IndPostList.Num")]
    public async Task MissingOrUnmatchedXmlNumbersDeferAndRecoverWithoutGuidMembership(string? waybillNumber, string reason)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", parcel));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(parcel.Id, waybillNumber, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Is.Empty);
        Assert.That(monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message,
            Does.Contain(reason).And.Contain("CMR-1").And.Contain(MainDec.ToString()));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(Guid.NewGuid(), parcel.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Is.Empty, "Discovery retry must honor its backoff");
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("0001"));
    }

    [TestCase("2026-11-18T23:40:00Z", "2026-11-19T02:40:00+03:00", null)]
    [TestCase("2026-11-19T02:40:00+03:00", "2026-11-18T23:40:00Z", null)]
    [TestCase("2026-11-18T08:30:00Z", "2026-11-18T11:30:00+03:00", "2026-11-18T08:30:00Z")]
    [TestCase("2026-11-18T08:30:00Z", null, null)]
    [TestCase(null, "2026-11-18T08:30:00Z", null)]
    public async Task SendsDecisionTimeOnlyWhenLinkedShipmentsAgreeOnTheWrittenDay(
        string? firstDate, string? secondDate, string? expectedDate)
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001") with { Id = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var second = Parcel(first.Number) with { Id = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        monitor.Put(Snapshot("CMR-1", first, second));
        var shipments = DecisionShipmentXml(first, firstDate) + DecisionShipmentXml(second, secondDate);
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{shipments}</AltaExpressCargoDeclaration>";

        await monitor.PollAsync();

        var decisionAt = monitor.Submissions.Single().Assignments.Single().Decision.DecisionAt;
        var expected = expectedDate is null
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(expectedDate, CultureInfo.InvariantCulture);
        Assert.That(decisionAt, Is.EqualTo(expected));
        Assert.That(decisionAt?.Offset, Is.EqualTo(expected?.Offset));
    }

    [Test]
    public async Task DefersAssignmentWhenLinkedShipmentsDisagreeOnTheDecisionInstant()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel(first.Number);
        monitor.Put(Snapshot("CMR-1", first, second));
        var shipments = DecisionShipmentXml(first, "2026-11-18T08:30:00Z") +
            DecisionShipmentXml(second, "2026-11-18T08:31:00Z");
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{shipments}</AltaExpressCargoDeclaration>";

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        var warning = monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message;
        Assert.That(warning, Does.Contain("TaxBase_DecisionDate").And.Contain(MainDec.ToString()));
    }

    private static string DecisionShipmentXml(AltaParcel parcel, string? decisionDate)
    {
        var date = decisionDate is null ? "" : $"<TaxBase_DecisionDate>{decisionDate}</TaxBase_DecisionDate>";
        return ShipmentXml(parcel.Id, parcel.Number, date + ValidGoodsLine);
    }

    private static string ShipmentXml(Guid parcelId, string? waybillNumber, string details)
    {
        var numberElement = waybillNumber is null
            ? ""
            : $"<HouseWaybillDetails_PrDocumentNumber>{waybillNumber}</HouseWaybillDetails_PrDocumentNumber>";
        return $"""
            <GoodsShipment_HouseShipment>
              <IndGid>{parcelId}</IndGid>
              {numberElement}
              {details}
            </GoodsShipment_HouseShipment>
            """;
    }

    [TestCase("<AltaExpressCargoDeclaration>", "Could not parse DEC XML in Docs.BLOB")]
    [TestCase("<AltaIndPost/>", "must have an AltaExpressCargoDeclaration root element")]
    public async Task DeferredDocumentWarningIdentifiesTheXmlFailure(string xml, string reason)
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        monitor.Source.DeclarationXml[MainDec] = xml;

        await monitor.PollAsync();

        Assert.That(monitor.Submissions, Is.Empty);
        var warning = monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message;
        Assert.That(warning, Does.StartWith("Deferred Alta Alta / CMR-1 /")
            .And.Contain(reason).And.Contain(MainDec.ToString()));
    }

    [Test]
    public async Task FailedWorklistRetainsBaselineAndReentryReplaysIt()
    {
        using var monitor = new MonitoringFixture();
        var snapshot = Snapshot("CMR-1", Parcel("0001"));
        monitor.Put(snapshot);
        await monitor.PollAsync();

        monitor.WorklistStatus = HttpStatusCode.Forbidden;
        await monitor.PollAsync();
        monitor.WorklistStatus = HttpStatusCode.OK;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Source.Lookups, Has.Count.EqualTo(2));

        monitor.Cmrs = [];
        await monitor.PollAsync();
        monitor.Put(snapshot);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AConflictRefreshThatRetiresTheRegisterClearsItsSavedAssignments()
    {
        using var monitor = new MonitoringFixture();
        var original = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", original));
        await monitor.PollAsync();

        var expanded = Snapshot("CMR-1", original, Parcel("0002"));
        monitor.Put(expanded);
        monitor.ConflictNextSubmission = true;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("0002"));

        monitor.Put(expanded);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Select(item => item.ParcelNumber),
            Is.EqualTo(new[] { "0001", "0002" }));
    }

    [Test]
    public async Task TimedOutGroupsAreSplitAndAUniversalTimeoutHasABoundedBudget()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")), Snapshot("CMR-2", Parcel("0002")));
        monitor.Source.MaxRegistersPerRead = 1;
        await monitor.PollAsync();
        Assert.That(monitor.Source.GroupSizes, Is.EqualTo(new[] { 2, 1, 1 }));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
        monitor.Source.GroupSizes.Clear();
        await monitor.PollAsync();
        Assert.That(monitor.Source.GroupSizes, Is.EqualTo(new[] { 1, 1 }));

        monitor.Put(Enumerable.Range(10, 20).Select(i => Snapshot($"CMR-{i}", Parcel(i.ToString()))).ToArray());
        monitor.Source.GroupSizes.Clear();
        monitor.Source.MaxRegistersPerRead = 0;
        await monitor.PollAsync();
        Assert.That(monitor.Source.GroupSizes, Is.EqualTo(new[] { 20, 10, 5 }));
    }

    [Test]
    public async Task RetriesReadCurrentGoodsAndKeepPerNumberAcknowledgements()
    {
        using var monitor = new MonitoringFixture { RejectNumber = "0002" };
        var first = Parcel("0001");
        var second = Parcel("0002");
        var third = Parcel("0003");
        monitor.Put(Snapshot("CMR-1", first, second, third));
        monitor.Source.Missing = "0003";

        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Select(item => item.ParcelNumber),
            Is.EqualTo(new[] { "0001", "0002" }));

        monitor.Source.Missing = null;
        monitor.Source.Description = "Updated goods";
        monitor.Clock.UtcNow += TimeSpan.FromHours(2);
        await monitor.PollAsync();
        var retried = monitor.Submissions.Last().Assignments.Single();
        Assert.That(retried.ParcelNumber, Is.EqualTo("0003"));
        Assert.That(retried.Items.Select(item => item.Description), Is.EqualTo(new[] { "Updated goods" }));
        Assert.That(monitor.Source.Lookups.Last(), Is.EquivalentTo(new[] { "0001", "0002", "0003" }));
    }

    [Test]
    public async Task ConflictingGoodsForOneParcelNumberStayPending()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", first, second));
        monitor.Source.ParcelDescriptions[second.Id] = "Different goods";

        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Is.Empty);

        monitor.Source.ParcelDescriptions.Clear();
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().Items, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AStaleDispatchDoesNotAcknowledgeWorkInTheNewTarget()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        monitor.OnSubmit = () => monitor.Configuration.Current = monitor.Configuration.Current with
        {
            Databases = [new RuntimeDatabaseTarget("Alta", "new source")]
        };

        await monitor.PollAsync();
        monitor.OnSubmit = null;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ReplacedButEquivalentCoreOptionsDuringTheSourceReadDoNotDelayThePost()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        monitor.Source.AfterRead = () => monitor.Options.Set(new CoreOptions
        {
            BaseUrl = "https://core.example", Email = "writer", Password = "secret"
        });

        await monitor.PollAsync();

        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("0001"));
    }

    [Test]
    public async Task DuplicateNumberRowsMustAgreeOnDecisionRegardlessOfReferences()
    {
        using var monitor = new MonitoringFixture();
        var confirmed = Parcel("0001");
        var duplicate = new AltaParcel(Guid.NewGuid(), "0001", "invalid reference", null, null);
        monitor.Put(Snapshot("CMR-1", confirmed, duplicate));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Is.Empty);
        monitor.Put(Snapshot("CMR-1", confirmed, duplicate with { DeclarationReference = null, Decision = "10" }));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("0001"));
    }

    [Test]
    public async Task QuartzDropsOverlappingAndLateFiringsThenAllowsTheNextOne()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var initial = clock.UtcNow;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var schedule = new QuartzMonitoringSchedule(clock, async _ =>
        {
            calls++;
            await release.Task;
        }, CancellationToken.None);

        var active = schedule.RunAsync(initial);
        await schedule.RunAsync(initial.AddMinutes(1));
        Assert.That(calls, Is.EqualTo(1));

        clock.UtcNow = initial.AddMinutes(4);
        release.SetResult();
        await active;
        await schedule.RunAsync(initial.AddMinutes(2));
        Assert.That(calls, Is.EqualTo(1));

        await schedule.RunAsync(initial.AddMinutes(5));
        Assert.That(calls, Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task QuartzMonitoringCycleObservesHostAndFiringCancellation(bool cancelHost)
    {
        using var hostCancellation = new CancellationTokenSource();
        using var firingCancellation = new CancellationTokenSource();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var schedule = new QuartzMonitoringSchedule(clock, token =>
        {
            started.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, hostCancellation.Token);

        var cycle = schedule.RunAsync(clock.UtcNow, firingCancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (cancelHost ? hostCancellation : firingCancellation).Cancel();

        Assert.That(async () => await cycle.WaitAsync(TimeSpan.FromSeconds(5)),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task FinalQuartzFiringStillSubmitsAfterTheScheduleHasNoNextOccurrence()
    {
        using var fixture = new MonitoringFixture();
        var settings = new ServiceOptions { Enabled = true, MonitoringCron = "0 0 20 1 1 ? 2026", MonitoringTimeZone = "UTC" };
        using var provider = new RuntimeConfigurationProvider(new TestOptionsMonitor<ServiceOptions>(settings),
            fixture.Options, new TestOptionsMonitor<DatabaseMonitoringOptions>(new()
            {
                Targets = [new DatabaseTargetOptions { Enabled = true, Name = "Alta", ConnectionString = "Server=db" }]
            }), new CoreUris(false));

        var configuration = provider.GetValidated(scheduleFrom: fixture.Clock.UtcNow);
        var cron = new CronExpression(settings.MonitoringCron, TimeZoneInfo.Utc);
        var finalFiring = cron.GetNextValidTimeAfter(fixture.Clock.UtcNow)!.Value;
        fixture.Put(Snapshot("CMR-1", Parcel("0001")));
        var monitor = fixture.CreateMonitor(provider);
        await using var schedule = new QuartzMonitoringSchedule(fixture.Clock,
            token => monitor.RunAsync(configuration, token), CancellationToken.None);

        fixture.Clock.UtcNow = finalFiring.AddSeconds(1);
        Assert.That(cron.GetNextValidTimeAfter(fixture.Clock.UtcNow), Is.Null);
        await schedule.RunAsync(finalFiring);

        Assert.That(fixture.Submissions.SelectMany(batch => batch.Assignments).Select(item => item.ParcelNumber),
            Is.EqualTo(new[] { "0001" }));
    }

    [Test]
    public void ConfiguredExampleRunsAtSevenMoscowTimes()
    {
        var options = new ServiceOptions();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(options.MonitoringTimeZone);
        var cron = new CronExpression(options.MonitoringCron, zone);
        var cursor = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var localHours = new List<int>();
        for (var i = 0; i < 7; i++)
        {
            cursor = cron.GetNextValidTimeAfter(cursor)!.Value;
            localHours.Add(TimeZoneInfo.ConvertTime(cursor, zone).Hour);
        }
        Assert.That(localHours, Is.EqualTo(new[] { 8, 10, 12, 14, 16, 18, 20 }));
        Assert.That(TimeZoneInfo.ConvertTime(cron.GetNextValidTimeAfter(cursor)!.Value, zone).Day, Is.EqualTo(2));
    }

    [TestCase("0.12345678901234567890123456789", false)]
    [TestCase("-0.001", true)]
    [TestCase("001.2300", true)]
    [TestCase("1,23", false)]
    public void AltaNumericParsingRejectsRoundingAndHostSpecificSeparators(string text, bool valid)
    {
        Assert.That(AltaSourceValues.TryReadDecimal(text, out _), Is.EqualTo(valid));
    }

    [Test]
    public async Task DeclarationXmlExposesOnlyPaymentsForTheIdentifiedParcel()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var linkedGid = id.ToString("B");
        var xml = $"""
            <?xml version="1.0" encoding="windows-1251"?>
            <AltaExpressCargoDeclaration>
              <GoodsShipment_TotalPaymentAmountDetails_Amount>200.00</GoodsShipment_TotalPaymentAmountDetails_Amount>
              <GoodsShipment_HouseShipment>
                <IndGid>{linkedGid}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                <TaxBase_DecisionDate>2026-04-16T12:37:45+03:00</TaxBase_DecisionDate>
                <CustomsPaymentDetails><PaymentModeCode>1010</PaymentModeCode><PaymentCurrencyCode>643</PaymentCurrencyCode><PaymentAmount>100.00</PaymentAmount></CustomsPaymentDetails>
                <UnifiedGrossWeightQuantity_GoodsQuantity>0.245</UnifiedGrossWeightQuantity_GoodsQuantity>
                <UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>166</UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>
                {ValidGoodsLine}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment>
                <IndGid>{other:D}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0002</HouseWaybillDetails_PrDocumentNumber>
                <CustomsPaymentDetails><PaymentModeCode>unknown</PaymentModeCode><PaymentCurrencyCode>643</PaymentCurrencyCode><PaymentAmount>100.00</PaymentAmount></CustomsPaymentDetails>
              </GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """;
        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(xml));
        var result = await AltaDeclarationDocument.ReadAsync(stream, CancellationToken.None);
        var shipment = result.Shipments["0001"].First().Shipment!;
        Assert.That(shipment.Number, Is.EqualTo("0001"));
        Assert.That(shipment.Payments, Is.EqualTo(new[] { new AltaPayment("customsFee", 100m, "RUB") }));
        Assert.That(shipment.DecisionAt, Is.EqualTo(new DateTimeOffset(2026, 4, 16, 12, 37, 45, TimeSpan.FromHours(3))));
        Assert.That(shipment.WeightKg, Is.EqualTo(0.245m));
        Assert.That(result.Shipments["0002"].Single().Shipment, Is.Null);
        Assert.That(result.Shipments["0002"].Single().Failure, Does.StartWith("Invalid CustomsPaymentDetails #1/PaymentModeCode"));
    }

    [Test]
    public async Task DeclarationXmlReturnsEveryGoodsLineForTheSelectedIndPostRowsInOrder()
    {
        var id = Guid.NewGuid();
        var second = Guid.NewGuid();
        var other = Guid.NewGuid();
        var expected = Enumerable.Range(1, 6).Select(i =>
            new AltaGoods($"УИН: 000{i}; Goods", i == 6 ? null : "0012345678", i, i + 0.25m)).ToArray();
        expected[0] = expected[0] with { Description = $"  {expected[0].Description}  " };
        // Preserve parseable values so Core can record any business validation errors.
        expected[1] = expected[1] with { Quantity = 1.5m };
        expected[2] = expected[2] with { Quantity = 0m, TotalCost = -1m };
        expected[4] = expected[0];
        var lines = string.Concat(expected.Select(item => FormattableString.Invariant($"""
            <GoodsItemDetails>
              <GoodsDescription>{item.Description}</GoodsDescription>
              <GoodsTNVEDCode>{item.TnVed}</GoodsTNVEDCode>
              <SupplementaryQuantity_GoodsQuantity>{item.Quantity}</SupplementaryQuantity_GoodsQuantity>
              <TotalGoodsNumeric>100</TotalGoodsNumeric>
              <CAValueAmount><CurrencyQuantity>{item.TotalCost}</CurrencyQuantity><CurrencyCode>UZS</CurrencyCode></CAValueAmount>
              <CAValueAmount><CurrencyQuantity>100.00</CurrencyQuantity><CurrencyCode>RUB</CurrencyCode></CAValueAmount>
              <CustomsCost_CurrencyQuantity>200.00</CustomsCost_CurrencyQuantity>
            </GoodsItemDetails>
            """)));
        var xml = $"""
            <AltaExpressCargoDeclaration xmlns="urn:alta">
              <GoodsShipment_HouseShipment>
                <IndGid>{id:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                {lines}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment>
                <IndGid>{other:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                {lines}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment>
                <IndGid>{second:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0002</HouseWaybillDetails_PrDocumentNumber>
                <GoodsItemDetails>
                  <GoodsDescription>Second shipment goods</GoodsDescription>
                  <SupplementaryQuantity_GoodsQuantity>1</SupplementaryQuantity_GoodsQuantity>
                  <CAValueAmount><CurrencyQuantity>5.00</CurrencyQuantity></CAValueAmount>
                </GoodsItemDetails>
              </GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var result = await AltaDeclarationDocument.ReadAsync(stream, CancellationToken.None);

        Assert.That(result.Shipments.Keys, Is.EquivalentTo(new[] { "0001", "0002" }));
        Assert.That(result.Shipments["0001"].First().Shipment!.Goods, Is.EqualTo(expected));
        Assert.That(result.Shipments["0002"].Single().Shipment!.Goods, Is.EqualTo(new[] { new AltaGoods("Second shipment goods", null, 1, 5) }));
    }

    [TestCase("123456789012345678901234567890", "10.00", "Invalid GoodsItemDetails #2/SupplementaryQuantity_GoodsQuantity")]
    [TestCase("1", "0.12345678901234567890123456789", "Invalid GoodsItemDetails #2/CAValueAmount/CurrencyQuantity")]
    [TestCase("1", "", "Missing GoodsItemDetails #2/CAValueAmount/CurrencyQuantity")]
    public async Task IncompleteXmlGoodsLinePreventsPartialGoodsList(string quantity, string total, string reason)
    {
        var id = Guid.NewGuid();
        var xml = $"""
            <AltaExpressCargoDeclaration>
              <GoodsShipment_HouseShipment>
                <IndGid>{id:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                <GoodsItemDetails>
                  <GoodsDescription>Valid goods</GoodsDescription>
                  <SupplementaryQuantity_GoodsQuantity>1</SupplementaryQuantity_GoodsQuantity>
                  <CAValueAmount><CurrencyQuantity>10.00</CurrencyQuantity></CAValueAmount>
                </GoodsItemDetails>
                <GoodsItemDetails>
                  <GoodsDescription>Invalid goods</GoodsDescription>
                  <SupplementaryQuantity_GoodsQuantity>{quantity}</SupplementaryQuantity_GoodsQuantity>
                  <CAValueAmount><CurrencyQuantity>{total}</CurrencyQuantity></CAValueAmount>
                </GoodsItemDetails>
              </GoodsShipment_HouseShipment>
            </AltaExpressCargoDeclaration>
            """;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var result = await AltaDeclarationDocument.ReadAsync(stream, CancellationToken.None);

        Assert.That(result.Shipments["0001"].First().Shipment, Is.Null);
        Assert.That(result.Shipments["0001"].First().Failure, Does.StartWith(reason));
    }

    private static readonly Guid MainDec = Guid.NewGuid();

    [TestCase(true)]
    [TestCase(false)]
    public async Task DiscoveryPreservesIndividualUnresolvedShipmentsAcrossRepeatedOrEmptyReads(bool emptyRead)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", parcel));
        var unknown = ShipmentXml(Guid.NewGuid(), "unmatched", ValidGoodsLine);
        var secondId = Guid.NewGuid();
        var secondUnknown = ShipmentXml(secondId, "unmatched", ValidGoodsLine);
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{unknown}{secondUnknown}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        if (emptyRead)
            monitor.Source.DeclarationXml[MainDec] = "<AltaExpressCargoDeclaration/>";
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{unknown}{ShipmentXml(secondId, parcel.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(2);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo(parcel.Number));
    }

    [Test]
    public async Task DiscoveryRecoveryResetsBackoffForLaterIndependentFailures()
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        monitor.Put(Snapshot("CMR-1", parcel));
        var invalid = $"<AltaExpressCargoDeclaration>{ShipmentXml(parcel.Id, "unmatched", ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Source.DeclarationXml[MainDec] = invalid;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await monitor.PollAsync();
            monitor.Clock.UtcNow += TimeSpan.FromHours(1);
        }
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(parcel.Id, parcel.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = invalid;
        await monitor.PollAsync();
        var warnings = monitor.Logger.Entries.Count(entry => entry.Level == LogLevel.Warning);
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Logger.Entries.Count(entry => entry.Level == LogLevel.Warning), Is.EqualTo(warnings + 1));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DiscoveryRetryDoesNotTransferToAnInsertedOrRetiredXmlShipment(bool removeUnresolved)
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0002");
        monitor.Put(Snapshot("CMR-1", first, second));
        var valid = ShipmentXml(first.Id, first.Number, ValidGoodsLine);
        var unresolved = ShipmentXml(Guid.NewGuid(), "unmatched", ValidGoodsLine);
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{valid}{unresolved}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        var addition = ShipmentXml(second.Id, second.Number, ValidGoodsLine);
        monitor.Source.DeclarationXml[MainDec] = removeUnresolved
            ? $"<AltaExpressCargoDeclaration>{valid}</AltaExpressCargoDeclaration>"
            : $"<AltaExpressCargoDeclaration>{valid}{addition}{unresolved}</AltaExpressCargoDeclaration>";
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        if (removeUnresolved)
        {
            monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{valid}{addition}</AltaExpressCargoDeclaration>";
            monitor.Clock.UtcNow += TimeSpan.FromMinutes(2);
            await monitor.PollAsync();
        }
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo(first.Number));
    }

    [Test]
    public async Task DiscoveryRetryDoesNotQueueUnrelatedXmlOnlyMembers()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0002");
        monitor.Put(Snapshot("CMR-1", first, second));
        var unresolved = ShipmentXml(Guid.NewGuid(), "unmatched", ValidGoodsLine);
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}{unresolved}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}{unresolved}{ShipmentXml(second.Id, second.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo(first.Number));
    }

    [Test]
    public async Task ChangedRowSurvivesIncompleteXmlMembershipUntilDueRecovery()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0002");
        monitor.Put(Snapshot("CMR-1", first));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", first, second));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}{ShipmentXml(second.Id, null, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}{ShipmentXml(second.Id, second.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo(second.Number));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task FormerMemberChangesDoNotResetAcknowledgementWithoutCurrentXmlMembership()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0002");
        monitor.Put(Snapshot("CMR-1", first, second));
        var original = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Source.DeclarationXml[MainDec] = original;
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(second.Id, second.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Put(Snapshot("CMR-1", first with { Decision = "90" }, second));
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = original;
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Logger.Entries.Where(entry => entry.Level == LogLevel.Warning), Is.Empty);
    }

    [TestCase(null, "")]
    [TestCase("invalid", "<IndGid>not-a-guid</IndGid>")]
    [TestCase("", "<IndGid>{00000000-0000-0000-0000-000000000001}</IndGid>")]
    [TestCase("{00000000-0000-0000-0000-000000000002}", "")]
    public async Task XmlNumbersDiscoverMembersWithoutUsableReferencesOrIndGid(string? reference, string indGid)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("000Ab c") with { DeclarationReference = reference };
        monitor.Put(new AltaRegisterSnapshot("CMR-1",
            new Dictionary<Guid, AltaDeclaration> { [MainDec] = new(MainDec, "DEC-1", "40") },
            new Dictionary<Guid, AltaParcel> { [parcel.Id] = parcel }));
        monitor.Source.DeclarationXml[MainDec] = $"""
            <AltaExpressCargoDeclaration><GoodsShipment_HouseShipment>
            {indGid}<HouseWaybillDetails_PrDocumentNumber>&#x2003;000Ab c&#xA0;</HouseWaybillDetails_PrDocumentNumber>
            {ValidGoodsLine}</GoodsShipment_HouseShipment></AltaExpressCargoDeclaration>
            """;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("000Ab c"));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Source.XmlReads, Is.EqualTo(new[] { MainDec, MainDec }));
    }

    [TestCase("001", "01")]
    [TestCase("AbC", "abc")]
    [TestCase("A B", "AB")]
    public async Task XmlNumbersPreserveLeadingZerosCaseAndInternalCharacters(string tableNumber, string xmlNumber)
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel(tableNumber);
        monitor.Put(Snapshot("CMR-1", parcel));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(parcel.Id, xmlNumber, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Is.Empty);
        Assert.That(monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message,
            Does.Contain("HouseWaybillDetails_PrDocumentNumber").And.Contain(xmlNumber).And.Contain("CMR-1"));
    }

    [Test]
    public async Task XmlOnlyMembershipChangesDoNotQueueFreshOrAcknowledgedWork()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var second = Parcel("0002");
        monitor.Put(Snapshot("CMR-1", first, second));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(second.Id, second.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}{ShipmentXml(second.Id, second.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Put(Snapshot("CMR-1", first, second with { DeclarationReference = "invalid-but-changed" }));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo(second.Number));
    }

    [Test]
    public async Task SharedParcelHasIndependentDecAcknowledgementsAndRetries()
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001");
        var secondDec = Guid.NewGuid();
        var snapshot = Snapshot("CMR-1", parcel);
        monitor.Put(snapshot with { Declarations = new Dictionary<Guid, AltaDeclaration>
        {
            [MainDec] = new(MainDec, "DEC-1", "40"), [secondDec] = new(secondDec, "DEC-2", "40")
        } });
        monitor.Source.DeclarationXml[MainDec] = "<AltaExpressCargoDeclaration>";
        monitor.Source.DeclarationXml[secondDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(parcel.Id, parcel.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().DecCode, Is.EqualTo("DEC-2"));
        monitor.Source.DeclarationXml[MainDec] = monitor.Source.DeclarationXml[secondDec];
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Select(batch => batch.DecCode), Is.EqualTo(new[] { "DEC-2", "DEC-1" }));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task NewlyNumberedDecDiscoversUnchangedRowsWithoutAReference()
    {
        using var monitor = new MonitoringFixture();
        var parcel = Parcel("0001") with { DeclarationReference = null };
        var snapshot = new AltaRegisterSnapshot("CMR-1", new Dictionary<Guid, AltaDeclaration>
        {
            [MainDec] = new(MainDec, null, "40")
        }, new Dictionary<Guid, AltaParcel> { [parcel.Id] = parcel });
        monitor.Put(snapshot);
        await monitor.PollAsync();
        Assert.That(monitor.Source.XmlReads, Is.Empty);
        Assert.That(monitor.Logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message, Does.Contain("parcel count unknown"));
        monitor.Source.DeclarationXml[MainDec] = $"<AltaExpressCargoDeclaration>{ShipmentXml(Guid.NewGuid(), parcel.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Put(snapshot with { Declarations = new Dictionary<Guid, AltaDeclaration> { [MainDec] = new(MainDec, "DEC-1", "40") } });
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo(parcel.Number));
    }

    [Test]
    public async Task CmrMembershipIsIsolatedEvenWhenParcelNumbersAndIndGidAreShared()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001");
        var secondDec = Guid.NewGuid();
        var otherCmr = Parcel("0001", secondDec) with { Decision = "90" };
        monitor.Put(Snapshot("CMR-1", first), Snapshot("CMR-2", otherCmr));
        var xml = $"<AltaExpressCargoDeclaration>{ShipmentXml(first.Id, first.Number, ValidGoodsLine)}</AltaExpressCargoDeclaration>";
        monitor.Source.DeclarationXml[MainDec] = xml;
        monitor.Source.DeclarationXml[secondDec] = xml;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single(batch => batch.CmrNumber == "CMR-1").Assignments.Single().Decision.Code, Is.EqualTo(10));
        Assert.That(monitor.Submissions.Single(batch => batch.CmrNumber == "CMR-2").Assignments.Single().Decision.Code, Is.EqualTo(90));
    }

    private static AltaParcel Parcel(string number, Guid? dec = null) =>
        new(Guid.NewGuid(), number, "{\\<" + (dec ?? MainDec).ToString("D") + "}", "10", null);

    private static AltaRegisterSnapshot Snapshot(string cmr, params AltaParcel[] parcels)
    {
        var declarations = parcels.Where(parcel => AltaSourceValues.ReadDeclarationReference(parcel.DeclarationReference) is not null)
            .GroupBy(parcel => AltaSourceValues.ReadDeclarationReference(parcel.DeclarationReference)!.Value)
            .ToDictionary(group => group.Key, group => new AltaDeclaration(group.Key, group.Key.ToString("N"), "10"));
        return new AltaRegisterSnapshot(cmr, declarations, parcels.ToDictionary(parcel => parcel.Id));
    }

    private sealed class MonitoringFixture : IDisposable
    {
        private readonly RecordingHttpHandler _handler;
        private readonly AltaCoreClient _core;
        private readonly AltaMonitor _monitor;
        public SourceFixture Source { get; } = new();
        public ListLogger<AltaMonitor> Logger { get; } = new();
        public MutableTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        public ConfigurationFixture Configuration { get; }
        public TestOptionsMonitor<CoreOptions> Options { get; }
        public List<AltaBatch> Submissions { get; } = [];
        public string[] Cmrs { get; set; } = [];
        public string? RejectNumber { get; init; }
        public HttpStatusCode WorklistStatus { get; set; } = HttpStatusCode.OK;
        public Action? OnSubmit { get; set; }
        public bool ConflictNextSubmission { get; set; }

        public MonitoringFixture()
        {
            var coreOptions = new CoreOptions { BaseUrl = "https://core.example", Email = "writer", Password = "secret" };
            Configuration = new ConfigurationFixture(new RuntimeConfiguration(
                new ServiceOptions { Enabled = true }, coreOptions, 1, [new RuntimeDatabaseTarget("Alta", "source")]));
            _handler = new RecordingHttpHandler(ReplyAsync);
            Options = new TestOptionsMonitor<CoreOptions>(coreOptions);
            _core = new AltaCoreClient(Options, new HttpFactory(_handler),
                new HttpRetryExecutor(new NoRetryDelay()), new CoreUris(false));
            _monitor = CreateMonitor(Configuration);
        }

        public AltaMonitor CreateMonitor(IRuntimeConfigurationProvider configuration) =>
            new(Source, _core, configuration, Clock, Logger);

        public Task PollAsync() => _monitor.RunAsync(Configuration.Current, CancellationToken.None);

        public void Put(params AltaRegisterSnapshot[] snapshots)
        {
            Cmrs = snapshots.Select(snapshot => snapshot.Cmr).ToArray();
            Source.Snapshots = snapshots.ToDictionary(snapshot => snapshot.Cmr);
        }

        private async Task<HttpResponseMessage> ReplyAsync(HttpRequestMessage request, int _, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
                return Reply(new { cmrs = Cmrs }, WorklistStatus);
            var json = await request.Content!.ReadAsStringAsync(token);
            var batch = JsonSerializer.Deserialize<AltaBatch>(json, AltaCoreClient.JsonOptions)!;
            Submissions.Add(batch);
            OnSubmit?.Invoke();
            if (ConflictNextSubmission)
            {
                ConflictNextSubmission = false;
                Cmrs = [];
                return Reply(new { code = "AltaScopeChanged" }, HttpStatusCode.Conflict);
            }
            return Reply(new AltaBatchResult(batch.CmrNumber, batch.DecCode, batch.Assignments.Count,
                batch.Assignments.Select((item, index) =>
                    new AltaItemResult(index, item.ParcelNumber == RejectNumber ? "error" : "applied")).ToArray()));
        }

        private static HttpResponseMessage Reply<T>(T value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value, AltaCoreClient.JsonOptions)) };

        public void Dispose() => _handler.Dispose();
    }

    private sealed class ConfigurationFixture(RuntimeConfiguration configuration) : IRuntimeConfigurationProvider
    {
        public RuntimeConfiguration Current { get; set; } = configuration;
        public RuntimeConfiguration GetValidated(DateTimeOffset? scheduleFrom = null) => Current;
    }

    private sealed class HttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SourceFixture : IAltaSource
    {
        public Dictionary<string, AltaRegisterSnapshot> Snapshots { get; set; } = [];
        public List<string[]> Lookups { get; } = [];
        public List<int> GroupSizes { get; } = [];
        public int MaxRegistersPerRead { get; set; } = int.MaxValue;
        public Action? AfterRead { get; set; }
        public string? Missing { get; set; }
        public Dictionary<Guid, string> DeclarationXml { get; } = [];
        public List<Guid> XmlReads { get; } = [];
        public string Description { get; set; } = "Original goods";
        public Dictionary<Guid, string> ParcelDescriptions { get; } = [];
        public IReadOnlyList<AltaPayment> Payments { get; set; } = [];

        public async Task<AltaSourceRead> ReadAsync(RuntimeDatabaseTarget target, IReadOnlyList<string> cmrs,
            CancellationToken token)
        {
            GroupSizes.Add(cmrs.Count);
            if (cmrs.Count > MaxRegistersPerRead)
                throw new TimeoutException();
            var snapshots = cmrs.Select(cmr => Snapshots[cmr]).ToArray();
            var requested = snapshots.SelectMany(snapshot => snapshot.Declarations.Values)
                .Where(declaration => !string.IsNullOrWhiteSpace(declaration.Number)).Select(declaration => declaration.Id)
                .Distinct().ToArray();
            if (requested.Length > 0)
                Lookups.Add(snapshots.SelectMany(snapshot => snapshot.Parcels.Values).Select(parcel => parcel.Number)
                    .Distinct(StringComparer.Ordinal).ToArray());
            var details = new Dictionary<Guid, AltaDeclarationDetails>();
            foreach (var declarationId in requested)
            {
                XmlReads.Add(declarationId);
                if (DeclarationXml.TryGetValue(declarationId, out var xml))
                {
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                    details.Add(declarationId, await AltaDeclarationDocument.ReadAsync(stream, token));
                    continue;
                }
                var members = snapshots.SelectMany(snapshot => snapshot.Parcels.Values)
                    .Where(parcel => AltaSourceValues.ReadDeclarationReference(parcel.DeclarationReference) == declarationId)
                    .ToArray();
                details.Add(declarationId, new AltaDeclarationDetails(members.GroupBy(parcel => parcel.Number.Trim(), StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => (IReadOnlyList<AltaShipmentRead>)group.Select(parcel =>
                        parcel.Number == Missing
                            ? new AltaShipmentRead(null, "Missing GoodsShipment_HouseShipment/GoodsItemDetails")
                            : new AltaShipmentRead(new AltaShipment(parcel.Number.Trim(), null, Payments, null,
                                [new(ParcelDescriptions.GetValueOrDefault(parcel.Id, Description), null, 1, 0)])))
                        .ToArray(), StringComparer.Ordinal)));
            }
            AfterRead?.Invoke();
            return new AltaSourceRead(snapshots, details);
        }
    }
}
