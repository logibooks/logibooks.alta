// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.Globalization;
using System.Net;
using Logibooks.Alta.Configuration;
using Logibooks.Alta.CoreApi;
using Logibooks.Alta.Database;
using Microsoft.Data.SqlClient;

namespace Logibooks.Alta.Monitoring;

internal sealed class AltaMonitor(
    IAltaSource source,
    AltaCoreClient core,
    IRuntimeConfigurationProvider configurationProvider,
    TimeProvider clock,
    ILogger<AltaMonitor> logger,
    IMssqlProbe? databaseProbe = null)
{
    private const int RegistersPerRead = 64;
    private const int TimedOutReadsPerCycle = 3;
    private readonly Dictionary<string, TargetState> _targets = new(StringComparer.Ordinal);

    public void Clear() => _targets.Clear();

    public async Task RunAsync(RuntimeConfiguration configuration, CancellationToken token)
    {
        CoreOptions scope;
        try
        {
            scope = core.CaptureConfiguration();
            if (!SameCoreOptions(configuration.Core, scope))
                return;
        }
        catch (CoreConfigurationException exception)
        {
            logger.LogWarning("Could not start Alta monitoring: {Failure}",
                SensitiveDataSanitizer.Sanitize(exception.Message, configuration));
            return;
        }

        var names = configuration.Databases.Select(target => target.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in _targets.Keys.Where(name => !names.Contains(name)).ToArray())
            _targets.Remove(name);

        var identity = new CoreIdentity(scope.BaseUrl.Trim().TrimEnd('/'), scope.Email.Trim());
        foreach (var target in configuration.Databases)
        {
            var revision = configuration.ScopeFor(target.Name);
            if (!_targets.TryGetValue(target.Name, out var existing) ||
                existing.Target != target || existing.Core != identity || existing.Revision != revision)
                _targets[target.Name] = new TargetState(target, identity, revision);
        }

        await Parallel.ForEachAsync(_targets.Values,
            new ParallelOptions { MaxDegreeOfParallelism = configuration.MaxConcurrentDatabaseProbes, CancellationToken = token },
            (target, cancellationToken) => new ValueTask(RunTargetAsync(target, configuration, scope, cancellationToken)));
    }

    private async Task RunTargetAsync(TargetState state, RuntimeConfiguration configuration, CoreOptions scope,
        CancellationToken token)
    {
        var target = state.Target;
        string[] cmrs;
        try
        {
            cmrs = (await RequestInScopeAsync(configuration, target,
                    current => core.RefreshWorklistAsync(current, target.Name, token), token))
                .Select(cmr => cmr.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Could not refresh Alta worklist for {DatabaseTarget}: {Failure}", target.Name,
                SensitiveDataSanitizer.Sanitize(AltaCoreClient.DescribeReadFailure(exception), configuration));
            if (IsCurrent(configuration, target, scope, token))
                await ProbeTargetAsync(target, configuration, token);
            return;
        }

        if (!IsCurrent(configuration, target, scope, token))
            return;
        var worklist = cmrs.ToHashSet(StringComparer.Ordinal);
        state.ReconcileMembership(worklist);
        logger.LogInformation("Alta worklist for {DatabaseTarget} contains {RegisterCount} register(s)", target.Name, cmrs.Length);
        if (cmrs.Length == 0)
            await ProbeTargetAsync(target, configuration, token);

        var start = Array.IndexOf(cmrs, state.ResumeAt);
        if (start > 0)
            cmrs = [.. cmrs[start..], .. cmrs[..start]];
        state.ResumeAt = null;
        var timeouts = 0;
        for (var offset = 0; offset < cmrs.Length;)
        {
            if (!IsCurrent(configuration, target, scope, token))
                return;

            var size = Math.Min(cmrs.Length - offset, state.ReadLimits.GetValueOrDefault(cmrs[offset], RegistersPerRead));
            var group = cmrs[offset..(offset + size)];
            var now = clock.GetUtcNow();
            AltaSourceRead read;
            try
            {
                read = await source.ReadAsync(target, group, token);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Alta source read failed for {DatabaseTarget}, group starting at {Cmr}: {Failure}",
                    target.Name, group[0], SensitiveDataSanitizer.Sanitize(exception.Message, configuration));
                if (exception is TimeoutException or OperationCanceledException or SqlException { Number: -2 or 1222 })
                {
                    if (size > 1)
                    {
                        // Save both smaller groups while retaining set-based reads on the normal path.
                        var half = size / 2;
                        state.ReadLimits[group[0]] = half;
                        var second = group[half];
                        state.ReadLimits[second] = Math.Min(size - half,
                            state.ReadLimits.GetValueOrDefault(second, RegistersPerRead));
                    }
                    if (++timeouts == TimedOutReadsPerCycle)
                    {
                        state.ResumeAt = cmrs[(offset + size) % cmrs.Length];
                        return;
                    }
                    if (size > 1)
                        continue;
                }
                offset += size;
                continue;
            }

            offset += size;
            if (!IsCurrent(configuration, target, scope, token))
                return;

            foreach (var snapshot in read.Registers)
            {
                state.Registers.TryGetValue(snapshot.Cmr, out var baseline);
                var current = CompareSnapshot(target, snapshot, baseline, read, now);
                state.Registers[snapshot.Cmr] = current;
                var declarations = current.Deliveries.Values.Where(delivery => delivery.Available && delivery.IsDue(now) &&
                        !string.IsNullOrWhiteSpace(delivery.Observation.Declaration.Number))
                    .GroupBy(delivery => delivery.Observation.Declaration.Id);
                if (!await SubmitDeclarationsAsync(configuration, scope, target, snapshot.Cmr, declarations, read, token))
                {
                    if (IsCurrent(configuration, target, scope, token) &&
                        core.GetWorklistStatus(target.Name) is { IsStale: false, Cmrs: { } refreshed })
                        state.ReconcileMembership(refreshed.Select(cmr => cmr.Trim()));
                    return;
                }
            }
        }
    }

    private async Task ProbeTargetAsync(RuntimeDatabaseTarget target, RuntimeConfiguration configuration, CancellationToken token)
    {
        if (databaseProbe is null)
            return;
        try
        {
            await databaseProbe.ProbeAsync(target, token);
            logger.LogInformation("MSSQL probe succeeded for database target {DatabaseTarget}", target.Name);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("MSSQL probe failed for database target {DatabaseTarget}: {Failure}", target.Name,
                SensitiveDataSanitizer.Sanitize(exception.Message, configuration));
        }
    }

    private RegisterState CompareSnapshot(RuntimeDatabaseTarget target, AltaRegisterSnapshot snapshot,
        RegisterState? baseline, AltaSourceRead read, DateTimeOffset now)
    {
        var current = baseline?.Deliveries
            .Where(pair => snapshot.Declarations.ContainsKey(pair.Key.DecId))
            .ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                Observation = new Observation(pair.Key.Number, snapshot.Declarations[pair.Key.DecId]),
                Available = false
            }) ?? [];
        var discoveries = new Dictionary<Guid, Discovery>();
        foreach (var declaration in snapshot.Declarations.Values)
        {
            var discovery = baseline?.Discoveries.GetValueOrDefault(declaration.Id) ?? new Discovery();
            discoveries.Add(declaration.Id, discovery);
            read.DeclarationDetails.TryGetValue(declaration.Id, out var details);
            var failure = string.IsNullOrWhiteSpace(declaration.Number)
                ? "Missing DEC number (ExpressCargoDeclarationList.RegNum and Docs.REGNUM are both blank or absent); parcel count unknown"
                : details is null ? "Missing Docs record with DOCTYP ExpressCargoDeclaration" : details.Failure;
            if (failure is not null)
            {
                if (discovery.IsDue(now))
                {
                    Warn(failure);
                    discovery.Defer(now);
                }
                continue;
            }
            if (!discovery.Initialized && !discovery.IsDue(now))
                continue;
            discovery.Initialized = true;
            if (details!.MembershipFailures is { Count: > 0 } failures)
            {
                if (discovery.IsDue(now))
                {
                    foreach (var reason in failures)
                        Warn(reason);
                    discovery.Defer(now);
                }
            }
            else
                discovery.ResetBackoff();

            foreach (var number in details.Shipments.Keys)
            {
                var key = (declaration.Id, number);
                var observation = new Observation(number, declaration);
                var delivery = current.GetValueOrDefault(key) ?? new Delivery(observation);
                var assignment = BuildAssignment(observation, read, out var reason);
                if (assignment is null)
                {
                    if (delivery.Validation.IsDue(now))
                    {
                        Warn($"Parcel {number}: {reason}");
                        delivery.Validation.Defer(now);
                    }
                    if (delivery.IsDue(now))
                        delivery.Defer(now);
                    current[key] = delivery;
                    continue;
                }

                // Compare successive observed versions, not only the last acknowledged value:
                // an uncertain B followed by A must send A even if an earlier A was acknowledged.
                if (delivery.LastTrigger is { } previous && !SameTrigger(previous, assignment))
                    delivery = new Delivery(observation);
                current[key] = delivery with
                {
                    LastTrigger = new DecisionTrigger(assignment.Decision.Code, assignment.Decision.DecisionAt, assignment.Payments),
                    Available = true, Validation = new Discovery()
                };
            }

            void Warn(string reason) => logger.LogWarning(
                "Deferred Alta {DatabaseTarget} / {Cmr} / DEC DOCGID {DecId}: {Reason}",
                target.Name, snapshot.Cmr, declaration.Id, reason);
        }
        return new RegisterState(current, discoveries);
    }

    private static bool SameTrigger(DecisionTrigger left, AltaAssignment right) =>
        left.Code == right.Decision.Code &&
        (left.DecisionAt is { } leftTime
            ? right.Decision.DecisionAt is { } rightTime && leftTime.EqualsExact(rightTime)
            : right.Decision.DecisionAt is null) &&
        left.Payments.SequenceEqual(right.Payments);

    private static AltaAssignment? BuildAssignment(Observation observation,
        AltaSourceRead read, out string? failure)
    {
        var declaration = observation.Declaration;
        if (!short.TryParse(declaration.Procedure, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            failure = string.IsNullOrWhiteSpace(declaration.Procedure)
                ? $"Missing customs procedure in ExpressCargoDeclarationList.CustomsModeCode for DEC {declaration.Id}"
                : $"Invalid customs procedure in ExpressCargoDeclarationList.CustomsModeCode for DEC {declaration.Id} (expected an integer from 0 to {short.MaxValue})";
            return null;
        }

        if (!read.DeclarationDetails.TryGetValue(declaration.Id, out var details))
        {
            failure = $"Missing Docs record for DEC {declaration.Id} with DOCTYP ExpressCargoDeclaration";
            return null;
        }
        if (details.Failure is { } documentFailure)
        {
            failure = $"DEC {declaration.Id}: {documentFailure}";
            return null;
        }

        if (!details.Shipments.TryGetValue(observation.ParcelNumber, out var matches))
        {
            failure = $"DEC {declaration.Id} XML has no HouseWaybillDetails_PrDocumentNumber '{observation.ParcelNumber}'";
            return null;
        }
        var shipments = new List<AltaShipment>();
        foreach (var result in matches)
        {
            if (result.Shipment is not { } shipment)
            {
                failure = $"DEC {declaration.Id} XML for parcel {observation.ParcelNumber}: {result.Failure}";
                return null;
            }
            shipments.Add(shipment);
        }

        var first = shipments[0];
        if (shipments.Any(item => item.DecisionCode != first.DecisionCode))
        {
            failure = $"Conflicting DEC XML Design codes across shipments for DEC {declaration.Id}";
            return null;
        }
        if (shipments.Any(item => !item.Payments.SequenceEqual(first.Payments)))
        {
            failure = $"Conflicting DEC XML CustomsPaymentDetails across shipments for DEC {declaration.Id}";
            return null;
        }
        var knownTimes = shipments.Select(item => item.DecisionAt).OfType<DateTimeOffset>().Distinct().Take(2).ToArray();
        if (knownTimes.Length > 1)
        {
            failure = $"Conflicting DEC XML TaxBase_DecisionDate values across shipments for DEC {declaration.Id}";
            return null;
        }

        if (shipments.Any(item => !item.Goods.SequenceEqual(first.Goods)))
        {
            failure = $"Conflicting DEC XML GoodsItemDetails across shipments for DEC {declaration.Id}";
            return null;
        }

        // Equal instants can represent different written dates when the offsets cross midnight.
        DateTimeOffset? decisionAt = first.DecisionAt is { } firstDecisionAt &&
            shipments.All(item => item.DecisionAt?.Date == firstDecisionAt.Date)
                ? shipments.Select(item => item.DecisionAt!.Value).OrderBy(time => time.Offset.Ticks).First()
                : null;
        var weights = shipments.Select(shipment => shipment.WeightKg)
            .Distinct().Take(2).ToArray();
        failure = null;
        return new AltaAssignment(observation.ParcelNumber, first.Goods,
            new AltaDecision(first.DecisionCode, declaration.Procedure!, decisionAt), first.Payments,
            weights.Length == 1 ? weights[0] : null);
    }

    private async Task<bool> SubmitDeclarationsAsync(RuntimeConfiguration configuration, CoreOptions scope,
        RuntimeDatabaseTarget target, string cmr, IEnumerable<IGrouping<Guid, Delivery>> declarations, AltaSourceRead read,
        CancellationToken token)
    {
        foreach (var declaration in declarations)
        {
            var ready = new List<(Delivery Delivery, AltaAssignment Assignment)>();
            foreach (var delivery in declaration.OrderBy(item => item.Observation.ParcelNumber, StringComparer.Ordinal))
            {
                var assignment = BuildAssignment(delivery.Observation, read, out var failure);
                if (assignment is null)
                {
                    logger.LogWarning("Deferred Alta {DatabaseTarget} / {Cmr} / {ParcelNumber}: {Reason}",
                        target.Name, cmr, delivery.Observation.ParcelNumber, failure);
                    delivery.Defer(clock.GetUtcNow());
                    continue;
                }
                ready.Add((delivery, assignment));
            }

            if (ready.Count == 0)
                continue;
            if (!IsCurrent(configuration, target, scope, token))
                return false;

            // Send all ready parcels for this DOCGID together. Different DOCGIDs can share a registration number.
            var decNumber = ready[0].Delivery.Observation.Declaration.Number!;
            try
            {
                var payload = new AltaBatch(cmr, decNumber, ready.Select(item => item.Assignment).ToArray());
                var result = await RequestInScopeAsync(configuration, target,
                    current => core.SubmitAsync(current, target.Name, payload, token), token);
                if (!IsCurrent(configuration, target, scope, token))
                    return false;
                foreach (var item in result.Results)
                {
                    var delivery = ready[item.Index].Delivery;
                    delivery.Handled = true;
                    if (item.Outcome == "error")
                    {
                        logger.LogWarning("Core rejected Alta {DatabaseTarget} / {Cmr} / {ParcelNumber} / DEC {Dec} ({DecId}): {Code} {Message}",
                            target.Name, cmr, delivery.Observation.ParcelNumber, decNumber, declaration.Key, item.Code,
                            SensitiveDataSanitizer.Sanitize(item.Message ?? "", configuration));
                    }
                }
                logger.LogInformation("Core saved {DecisionCount} Alta decisions for {DatabaseTarget} / {Cmr} / {Dec} ({DecId})",
                    result.AcceptedCount, target.Name, cmr, decNumber, declaration.Key);
            }
            catch (CoreRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict &&
                exception.Code is "AltaCmrUnavailable" or "AltaScopeChanged")
            {
                logger.LogWarning("Core worklist changed for {DatabaseTarget} / {Cmr}: {Code}", target.Name, cmr, exception.Code);
                return false;
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                if (!IsCurrent(configuration, target, scope, token))
                    return false;
                logger.LogWarning("Alta submission failed for {DatabaseTarget} / {Cmr} / {Dec} ({DecId}): {Failure}",
                    target.Name, cmr, decNumber, declaration.Key,
                    SensitiveDataSanitizer.Sanitize(AltaCoreClient.DescribeReadFailure(exception), configuration));
                foreach (var item in ready)
                    item.Delivery.Defer(clock.GetUtcNow());
            }
        }
        return true;
    }

    private async Task<T> RequestInScopeAsync<T>(RuntimeConfiguration configuration, RuntimeDatabaseTarget target,
        Func<CoreOptions, Task<T>> request, CancellationToken token)
    {
        var scope = Capture();
        try
        {
            return await request(scope);
        }
        catch (CoreConfigurationException) when (IsCurrent(configuration, target, scope, token))
        {
            // Reload can replace the options object with an equivalent instance while authenticating.
            // CoreConfigurationException occurs before dispatch, or while authenticating again after an explicit 401.
            return await request(Capture());
        }

        CoreOptions Capture()
        {
            var current = core.CaptureConfiguration();
            if (!SameCoreOptions(configuration.Core, current) || !IsCurrent(configuration, target, current, token))
                throw new CoreConfigurationException("Alta monitoring configuration changed.");
            return current;
        }
    }

    private bool IsCurrent(RuntimeConfiguration configuration, RuntimeDatabaseTarget target, CoreOptions scope,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var current = configurationProvider.GetValidated();
            return current.Service.Enabled && SameCoreOptions(current.Core, scope) &&
                current.Databases.Contains(target) && current.ScopeFor(target.Name) == configuration.ScopeFor(target.Name);
        }
        catch (RuntimeConfigurationException)
        {
            return false;
        }
    }

    internal static bool SameRuntime(RuntimeConfiguration left, RuntimeConfiguration right) =>
        left.MaxConcurrentDatabaseProbes == right.MaxConcurrentDatabaseProbes &&
        SameCoreOptions(left.Core, right.Core) && left.Databases.SequenceEqual(right.Databases) &&
        left.Databases.All(target => left.ScopeFor(target.Name) == right.ScopeFor(target.Name));

    private static bool SameCoreOptions(CoreOptions left, CoreOptions right) =>
        left.Enabled == right.Enabled && left.BaseUrl.Trim() == right.BaseUrl.Trim() &&
        left.Email.Trim() == right.Email.Trim() && left.Password == right.Password &&
        left.RequestTimeoutSeconds == right.RequestTimeoutSeconds && left.JwtRefreshSkewMinutes == right.JwtRefreshSkewMinutes;

    private sealed record CoreIdentity(string BaseUrl, string Writer);

    private sealed record TargetState(RuntimeDatabaseTarget Target, CoreIdentity Core, (long Global, long Target) Revision)
    {
        public Dictionary<string, RegisterState> Registers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> ReadLimits { get; } = new(StringComparer.Ordinal);
        public string? ResumeAt { get; set; }

        public void ReconcileMembership(IEnumerable<string> cmrs)
        {
            var membership = cmrs.ToHashSet(StringComparer.Ordinal);
            foreach (var retired in Registers.Keys.Where(cmr => !membership.Contains(cmr)).ToArray())
                Registers.Remove(retired);
            foreach (var retired in ReadLimits.Keys.Where(cmr => !membership.Contains(cmr)).ToArray())
                ReadLimits.Remove(retired);
        }
    }

    private sealed record RegisterState(
        Dictionary<(Guid DecId, string Number), Delivery> Deliveries, Dictionary<Guid, Discovery> Discoveries);

    private sealed record Observation(string ParcelNumber, AltaDeclaration Declaration);

    private sealed record DecisionTrigger(int Code, DateTimeOffset? DecisionAt, IReadOnlyList<AltaPayment> Payments);

    private sealed record Discovery : RetryState
    {
        public bool Initialized { get; set; }
    }

    private sealed record Delivery(Observation Observation) : RetryState
    {
        public DecisionTrigger? LastTrigger { get; init; }
        public bool Available { get; init; }
        public Discovery Validation { get; init; } = new();
    }
    private abstract record RetryState
    {
        private DateTimeOffset _nextAttempt;
        private int _retries;
        public bool Handled { get; set; }
        public bool IsDue(DateTimeOffset now) => !Handled && now >= _nextAttempt;

        public void ResetBackoff()
        {
            _nextAttempt = default;
            _retries = 0;
        }

        public void Defer(DateTimeOffset now)
        {
            _nextAttempt = now.AddMinutes(Math.Min(60, 1 << _retries));
            _retries = Math.Min(6, _retries + 1);
        }
    }
}
