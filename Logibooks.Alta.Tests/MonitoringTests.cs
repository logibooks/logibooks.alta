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
    [TestCase("10", 10)]
    [TestCase("10-выпуск товаров без уплаты таможенных платежей", 10)]
    [TestCase("   90 - refused  ", 90)]
    [TestCase("01", 1)]
    public async Task DesignReadsCodeWithoutDependingOnItsDescription(string design, int expected)
    {
        var result = await Parse(Wrap(Parcel("0001", design)));
        Assert.That(result.Shipments["0001"].Single().Shipment!.DecisionCode, Is.EqualTo(expected));
    }

    [TestCase(null, "Missing")]
    [TestCase("", "Missing")]
    [TestCase(" ", "Missing")]
    [TestCase("-1", "Invalid")]
    [TestCase("+10", "Invalid")]
    [TestCase("0", "Invalid")]
    [TestCase("100", "Invalid")]
    [TestCase("10.0", "Invalid")]
    [TestCase("10junk", "Invalid")]
    [TestCase("10-", "Invalid")]
    [TestCase("١٠", "Invalid")]
    public async Task InvalidDesignIdentifiesTheField(string? design, string reason)
    {
        var result = await Parse(Wrap(Parcel("0001", design)));
        Assert.That(result.Shipments["0001"].Single().Failure, Does.StartWith(reason).And.Contain("Design"));
    }

    [Test]
    public async Task MultipleDesignElementsAreInvalidEvenIfTheyAgree()
    {
        var result = await Parse(Wrap(Parcel("0001", "10", "<Design>10</Design>")));
        Assert.That(result.Shipments["0001"].Single().Failure, Does.Contain("exactly one"));
    }

    [Test]
    public async Task InitialIdleAndDecisionTimePaymentChangesUseXmlOnly()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        await monitor.PollAsync();
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "90")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().Decision.Code, Is.EqualTo(90));
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "90", "<TaxBase_DecisionDate>2026-12-10T12:00:00+03:00</TaxBase_DecisionDate>")));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "90", "<TaxBase_DecisionDate>2026-12-10T12:00:00+03:00</TaxBase_DecisionDate>" + Payment("1010", "100.00"))));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(4));
        Assert.That(monitor.Submissions.Last().Assignments.Single().Payments.Single().Amount, Is.EqualTo(100));
        Assert.That(monitor.Source.XmlReads, Has.Count.EqualTo(5));
    }

    [Test]
    public async Task NonTriggerEditsStayIdleAndLatestGoodsAndWeightAccompanyNextDecision()
    {
        using var monitor = new MonitoringFixture();
        var payments = Payment("1010", "1.00") + Payment("2010", "2.0");
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "10-old", payments)));
        await monitor.PollAsync();
        var latest = Parcel("0001", "10-new", Payment("2010", "2.00") + Payment("1010", "1.0") + Weight("2.5"), "Changed goods");
        monitor.Put(Snapshot("CMR-1", latest));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Put(Snapshot("CMR-1", latest.Replace("<Design>10-new", "<Design>11")));
        await monitor.PollAsync();
        var assignment = monitor.Submissions.Last().Assignments.Single();
        Assert.That(assignment.Items.Single().Description, Is.EqualTo("Changed goods"));
        Assert.That(assignment.WeightKg, Is.EqualTo(2.5m));
    }

    [TestCase(500)]
    [TestCase(501)]
    public async Task SubmitsAllParcelsFromOneDeclarationInOneRequest(int parcelCount)
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Enumerable.Range(1, parcelCount).Select(n => Parcel(n.ToString("D5"))).ToArray()));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments, Has.Count.EqualTo(parcelCount));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Source.XmlReads, Is.EqualTo(new[] { MainDec, MainDec }));
    }

    [Test]
    public async Task NewMembersAndOverlappingDeclarationsKeepIndependentAcknowledgements()
    {
        using var monitor = new MonitoringFixture();
        var second = Guid.NewGuid();
        monitor.Put(new XmlSnapshot("CMR-1", [new(MainDec, "SAME", Wrap(Parcel("0001"))), new(second, "SAME", Wrap(Parcel("0001", "90")))]));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
        monitor.Put(new XmlSnapshot("CMR-1", [new(MainDec, "SAME", Wrap(Parcel("0001"), Parcel("0002"))), new(second, "SAME", Wrap(Parcel("0001", "90")))]));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("0002"));
        Assert.That(monitor.Submissions, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task MembersMissingFromIndPostAreSubmittedAndOrdinalNumbersStayDistinct()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("  000Ab c "), Parcel("000ab c"), Parcel("00Ab c"), Parcel("000Abc")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Select(a => a.ParcelNumber),
            Is.EquivalentTo(new[] { "000Ab c", "000ab c", "00Ab c", "000Abc" }));
    }

    [Test]
    public async Task AmbiguousXmlIdentifiersNeverSelectAnArbitraryParcel()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("A", "10", "<HouseWaybillDetails_PrDocumentNumber>B</HouseWaybillDetails_PrDocumentNumber>"), Parcel("ready")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("ready"));
        Assert.That(monitor.Logger.Entries.Single(e => e.Level == LogLevel.Warning).Message,
            Does.Contain("#1/HouseWaybillDetails_PrDocumentNumber").And.Contain("exactly one"));
        monitor.Put(Snapshot("CMR-1", Parcel("A"), Parcel("ready")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("A"));
    }

    [Test]
    public async Task InvalidParcelDoesNotBlockOthersAndRecoversOnItsRetry()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("bad", "invalid"), Parcel("ready")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("ready"));
        Assert.That(monitor.Logger.Entries.Single(e => e.Level == LogLevel.Warning).Message,
            Does.Contain("Design").And.Contain("bad").And.Contain(MainDec.ToString()).And.Contain("CMR-1"));
        monitor.Put(Snapshot("CMR-1", Parcel("bad"), Parcel("ready")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("bad"));
    }

    [Test]
    public async Task MalformedAndMissingMembersSuspendRetriesWithoutStalePayloads()
    {
        using var monitor = new MonitoringFixture { FailNextSubmission = true };
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = "<AltaExpressCargoDeclaration>";
        monitor.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Source.DeclarationXml[MainDec] = Wrap(Parcel("another"));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().ParcelNumber, Is.EqualTo("another"));
        monitor.Source.DeclarationXml[MainDec] = Wrap(Parcel("0001", "10", Weight("3"), "Newest"));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Last().Assignments.Single().Items.Single().Description, Is.EqualTo("Newest"));
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = Wrap(Parcel("another"));
        await monitor.PollAsync();
        monitor.Source.DeclarationXml[MainDec] = Wrap(Parcel("0001", "10", "", "Goods alone"));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task UnknownOutcomeThenReversionSendsTheLatestValue()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "10")));
        await monitor.PollAsync();
        monitor.FailNextSubmission = true;
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "90")));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "10")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Select(b => b.Assignments.Single().Decision.Code), Is.EqualTo(new[] { 10, 90, 10 }));
    }

    [Test]
    public async Task FailedSqlReadDoesNotAdvanceTheXmlBaseline()
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "90")));
        monitor.Source.FailRead = true;
        await monitor.PollAsync();
        monitor.Source.FailRead = false;
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Select(b => b.Assignments.Single().Decision.Code), Is.EqualTo(new[] { 10, 90 }));
    }

    [Test]
    public async Task CoreItemErrorsAreHandledUntilAnEligibleXmlChange()
    {
        using var monitor = new MonitoringFixture { RejectNumber = "0001" };
        monitor.Put(Snapshot("CMR-1", Parcel("0001")));
        await monitor.PollAsync();
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "11")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task DuplicateTimestampProjectionIsStableWhenShipmentsAreReordered()
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001", "10", "<TaxBase_DecisionDate>2026-12-10T08:30:00Z</TaxBase_DecisionDate>");
        var second = Parcel("0001", "10", "<TaxBase_DecisionDate>2026-12-10T11:30:00+03:00</TaxBase_DecisionDate>");
        monitor.Put(Snapshot("CMR-1", first, second));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", second, first));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
        Assert.That(monitor.Submissions.Single().Assignments.Single().Decision.DecisionAt!.Value.Offset, Is.EqualTo(TimeSpan.Zero));
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "10", "<TaxBase_DecisionDate>2026-12-10T23:30:00Z</TaxBase_DecisionDate>")));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", Parcel("0001", "10", "<TaxBase_DecisionDate>2026-12-11T02:30:00+03:00</TaxBase_DecisionDate>")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(3), "Written offsets and dates must be compared exactly.");
    }

    [TestCase("2026-12-10T08:30:00Z", null)]
    [TestCase("2026-12-10T23:40:00Z", "2026-12-11T02:40:00+03:00")]
    public async Task DuplicateMissingTimesOrDifferentWrittenDaysOmitTheTimestamp(string firstTime, string? secondTime)
    {
        using var monitor = new MonitoringFixture();
        var first = Parcel("0001", "10", $"<TaxBase_DecisionDate>{firstTime}</TaxBase_DecisionDate>");
        var second = Parcel("0001", "10", secondTime is null ? "" : $"<TaxBase_DecisionDate>{secondTime}</TaxBase_DecisionDate>");
        monitor.Put(Snapshot("CMR-1", first, second));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().Decision.DecisionAt, Is.Null);
        monitor.Put(Snapshot("CMR-1", second, first));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(1));
    }

    [TestCase("90", "", "Design")]
    [TestCase("10", "<TaxBase_DecisionDate>2026-12-10T10:00:00Z</TaxBase_DecisionDate>", "TaxBase_DecisionDate")]
    [TestCase("10", "<CustomsPaymentDetails><PaymentModeCode>1010</PaymentModeCode><PaymentAmount>1</PaymentAmount><PaymentCurrencyCode>643</PaymentCurrencyCode></CustomsPaymentDetails>", "CustomsPaymentDetails")]
    public async Task ConflictingDuplicateShipmentsDeferOnlyTheirParcel(string code, string extra, string field)
    {
        using var monitor = new MonitoringFixture();
        monitor.Put(Snapshot("CMR-1",
            Parcel("conflict", "10", "<TaxBase_DecisionDate>2026-12-10T09:00:00Z</TaxBase_DecisionDate>"),
            Parcel("conflict", code, extra), Parcel("ready")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("ready"));
        Assert.That(monitor.Logger.Entries.Any(e => e.Message.Contains(field)), Is.True);
    }

    [Test]
    public async Task MissingNumbersAndUnnumberedDeclarationsHaveSpecificDiagnostics()
    {
        using var monitor = new MonitoringFixture();
        var unknown = Guid.NewGuid();
        monitor.Put(new XmlSnapshot("CMR-1", [new(unknown, null, Wrap(Parcel("unknown"))), new(MainDec, "DEC-1", Wrap(Parcel(" "), Parcel("ready")))]));
        await monitor.PollAsync();
        Assert.That(monitor.Source.XmlReads, Is.EqualTo(new[] { MainDec }));
        Assert.That(monitor.Submissions.Single().Assignments.Single().ParcelNumber, Is.EqualTo("ready"));
        Assert.That(monitor.Logger.Entries.Any(e => e.Message.Contains("parcel count unknown") && e.Message.Contains(unknown.ToString())), Is.True);
        Assert.That(monitor.Logger.Entries.Any(e => e.Message.Contains("HouseWaybillDetails_PrDocumentNumber")), Is.True);
        await monitor.PollAsync();
        Assert.That(monitor.Logger.Entries.Count(e => e.Level == LogLevel.Warning), Is.EqualTo(2));
    }

    [Test]
    public async Task CmrScopeAndDecRetirementKeepIndependentState()
    {
        using var monitor = new MonitoringFixture();
        var second = Guid.NewGuid();
        monitor.Put(Snapshot("CMR-1", Parcel("same")), new XmlSnapshot("CMR-2", [new(second, "DEC-2", Wrap(Parcel("same", "90")))]));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions.Single(b => b.CmrNumber == "CMR-1").Assignments.Single().Decision.Code, Is.EqualTo(10));
        Assert.That(monitor.Submissions.Single(b => b.CmrNumber == "CMR-2").Assignments.Single().Decision.Code, Is.EqualTo(90));
        monitor.Put(new XmlSnapshot("CMR-1", []));
        await monitor.PollAsync();
        monitor.Put(Snapshot("CMR-1", Parcel("same")));
        await monitor.PollAsync();
        Assert.That(monitor.Submissions, Has.Count.EqualTo(3));
    }

    [TestCase(" LIST ", " DOC ", "LIST")]
    [TestCase(null, " DOC ", "DOC")]
    [TestCase(" ", "	", null)]
    public void DeclarationNumberPreservesListThenDocumentFallback(string? list, string? document, string? expected) =>
        Assert.That(AltaSourceValues.ReadDeclarationNumber(list, document), Is.EqualTo(expected));

    private const string ValidGoodsLine = """
        <GoodsItemDetails><GoodsDescription>Goods</GoodsDescription>
        <SupplementaryQuantity_GoodsQuantity>1</SupplementaryQuantity_GoodsQuantity>
        <CAValueAmount><CurrencyQuantity>0</CurrencyQuantity></CAValueAmount></GoodsItemDetails>
        """;

    private static readonly Guid MainDec = Guid.NewGuid();
    private sealed record XmlDeclaration(Guid Id, string? Number, string Xml, string? Procedure = "40");
    private sealed record XmlSnapshot(string Cmr, XmlDeclaration[] Declarations);
    private static XmlSnapshot Snapshot(string cmr, params string[] shipments) => new(cmr, [new(MainDec, "DEC-1", Wrap(shipments))]);
    private static string Wrap(params string[] shipments) => "<AltaExpressCargoDeclaration>" + string.Concat(shipments) + "</AltaExpressCargoDeclaration>";
    private static string Parcel(string number, string? design = "10", string extra = "", string description = "Original goods") =>
        "<GoodsShipment_HouseShipment><HouseWaybillDetails_PrDocumentNumber>" + System.Security.SecurityElement.Escape(number) +
        "</HouseWaybillDetails_PrDocumentNumber>" + (design is null ? "" : "<Design>" + System.Security.SecurityElement.Escape(design) + "</Design>") +
        extra + ValidGoodsLine.Replace(">Goods<", ">" + System.Security.SecurityElement.Escape(description) + "<", StringComparison.Ordinal) +
        "</GoodsShipment_HouseShipment>";
    private static string Payment(string mode, string amount) => $"<CustomsPaymentDetails><PaymentModeCode>{mode}</PaymentModeCode><PaymentCurrencyCode>643</PaymentCurrencyCode><PaymentAmount>{amount}</PaymentAmount></CustomsPaymentDetails>";
    private static string Weight(string amount) => $"<UnifiedGrossWeightQuantity_GoodsQuantity>{amount}</UnifiedGrossWeightQuantity_GoodsQuantity><UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>166</UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>";
    private static async Task<AltaDeclarationDetails> Parse(string xml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await AltaDeclarationDocument.ReadAsync(stream, CancellationToken.None);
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
              <GoodsShipment_HouseShipment><Design>10</Design>
                <IndGid>{linkedGid}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                <TaxBase_DecisionDate>2026-04-16T12:37:45+03:00</TaxBase_DecisionDate>
                <CustomsPaymentDetails><PaymentModeCode>1010</PaymentModeCode><PaymentCurrencyCode>643</PaymentCurrencyCode><PaymentAmount>100.00</PaymentAmount></CustomsPaymentDetails>
                <UnifiedGrossWeightQuantity_GoodsQuantity>0.245</UnifiedGrossWeightQuantity_GoodsQuantity>
                <UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>166</UnifiedGrossWeightQuantity_MeasureUnitQualifierCode>
                {ValidGoodsLine}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment><Design>10</Design>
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
    public async Task DeclarationXmlReturnsEveryGoodsLineInOrder()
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
              <GoodsShipment_HouseShipment><Design>10</Design>
                <IndGid>{id:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                {lines}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment><Design>10</Design>
                <IndGid>{other:B}</IndGid>
                <HouseWaybillDetails_PrDocumentNumber>0001</HouseWaybillDetails_PrDocumentNumber>
                {lines}
              </GoodsShipment_HouseShipment>
              <GoodsShipment_HouseShipment><Design>10</Design>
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
              <GoodsShipment_HouseShipment><Design>10</Design>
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
        public bool FailNextSubmission { get; set; }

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

        public void Put(params XmlSnapshot[] snapshots)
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
            if (FailNextSubmission)
            {
                FailNextSubmission = false;
                return Reply(new { code = "UnknownOutcome" }, HttpStatusCode.ServiceUnavailable);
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
        public Dictionary<string, XmlSnapshot> Snapshots { get; set; } = [];
        public Dictionary<Guid, string> DeclarationXml { get; } = [];
        public List<Guid> XmlReads { get; } = [];
        public List<string[]> Lookups { get; } = [];
        public List<int> GroupSizes { get; } = [];
        public int MaxRegistersPerRead { get; set; } = int.MaxValue;
        public bool FailRead { get; set; }
        public Action? AfterRead { get; set; }

        public async Task<AltaSourceRead> ReadAsync(RuntimeDatabaseTarget target, IReadOnlyList<string> cmrs,
            CancellationToken token)
        {
            GroupSizes.Add(cmrs.Count);
            if (cmrs.Count > MaxRegistersPerRead) throw new TimeoutException();
            if (FailRead) throw new IOException("Simulated source read failure");
            var snapshots = cmrs.Select(cmr => Snapshots[cmr]).ToArray();
            var registers = snapshots.Select(snapshot => new AltaRegisterSnapshot(snapshot.Cmr,
                snapshot.Declarations.ToDictionary(d => d.Id, d => new AltaDeclaration(d.Id, d.Number, d.Procedure)))).ToArray();
            var details = new Dictionary<Guid, AltaDeclarationDetails>();
            foreach (var declaration in snapshots.SelectMany(s => s.Declarations).Where(d => !string.IsNullOrWhiteSpace(d.Number)).DistinctBy(d => d.Id))
            {
                XmlReads.Add(declaration.Id);
                details.Add(declaration.Id, await Parse(DeclarationXml.GetValueOrDefault(declaration.Id, declaration.Xml)));
            }
            if (details.Count > 0) Lookups.Add(details.Values.SelectMany(d => d.Shipments.Keys).ToArray());
            AfterRead?.Invoke();
            return new AltaSourceRead(registers, details);
        }
    }
}
