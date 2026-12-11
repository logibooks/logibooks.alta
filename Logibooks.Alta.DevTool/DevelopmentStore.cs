// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Logibooks.Alta.DevTool;

internal sealed class DevelopmentStore(SqlConnection connection, SqlTransaction transaction, TimeProvider? clock = null)
{
    private const string IndPostType = "IndPost";
    private const string DeclarationType = "ExpressCargoDeclaration";
    private static readonly string SqlWhitespace = new(
        Enumerable.Range(char.MinValue, char.MaxValue + 1).Select(value => (char)value).Where(char.IsWhiteSpace).ToArray());

    private sealed record ParcelRow(string Number, Guid Id, double? Weight,
        byte[]? Xml);

    private sealed record DeclarationRow(Guid Id, string Cmr, string Number, string Procedure, byte[]? Xml);

    public static async Task<string> RunAsync(string connectionString, Func<DevelopmentStore, Task<string>> operation)
    {
        var settings = new SqlConnectionStringBuilder(connectionString);
        if (!settings.InitialCatalog.Equals(DevelopmentDatabase.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The writer connection must select {DevelopmentDatabase.Name}.");

        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await DevelopmentDatabase.RequireMarkerAsync(connection);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var store = new DevelopmentStore(connection, transaction);
        await using var acquire = store.Command("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource=N'Logibooks.Alta.DevTool', @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=15000;
            SELECT @result;
            """);
        if ((int)(await acquire.ExecuteScalarAsync())! < 0)
            throw new InvalidDataException("Another Alta development write did not finish in time.");

        var result = await operation(store);
        await transaction.CommitAsync();
        return result;
    }

    public async Task<string> ImportAsync(string cmr, IReadOnlyList<IndPost> imported)
    {
        var existing = await ReadParcelsAsync(cmr, includeXml: true);
        var added = 0;
        foreach (var parcel in imported)
        {
            if (existing.TryGetValue(parcel.Number, out var row))
            {
                if (row.Number != parcel.Number || !IndPostXml.Equivalent(parcel, ReadSource(row, cmr)))
                    throw new InvalidDataException($"Parcel {parcel.Number} conflicts with an existing document in {cmr}.");
                continue;
            }

            var id = Guid.NewGuid();
            await InsertDocumentAsync(id, IndPostType, IndPostXml.Serialize(parcel.Document));
            await using var insert = Command("""
                INSERT dbo.IndPostList (DOCGID, AVIANUM, Num, ALLWEIGHT)
                VALUES (@id, @cmr, @number, @weight);
                """, ("@id", id), ("@cmr", cmr), ("@number", parcel.Number));
            insert.Parameters.Add("@weight", SqlDbType.Float).Value = parcel.WeightKg is { } weight ? (double)weight : DBNull.Value;
            await insert.ExecuteNonQueryAsync();
            added++;
        }
        return $"{cmr}: imported {added}, reused {imported.Count - added}.";
    }

    public async Task<string> DeclareAsync(string cmr, string number, string procedure, string[] parcelNumbers,
        bool allowReassignment, DateTimeOffset? decisionAt = null)
    {
        var declaration = await FindDeclarationAsync(number);
        var parcels = await ReadParcelsAsync(cmr, includeXml: declaration is null);
        if (allowReassignment && parcels.Count == 0)
            throw new InvalidDataException($"No parcels in {cmr}.");
        if (declaration is not null)
        {
            if (declaration.Cmr != cmr || declaration.Number != number || declaration.Procedure != procedure)
                throw new InvalidDataException($"DEC {number} already belongs to a different declaration.");
            var membership = IndPostXml.ReadDeclarationMembers(declaration.Xml, cmr, number);
            var members = membership.Keys.Select(member => FindParcel(parcels, cmr, member)).ToArray();
            IndPostXml.ValidateDecisionAt(membership, decisionAt, cmr, number);
            var selectionMatches = parcelNumbers.Length > 0
                ? parcelNumbers.ToHashSet(StringComparer.Ordinal).SetEquals(members.Select(parcel => parcel.Number))
                : !allowReassignment || members.Length == parcels.Count;
            if (!selectionMatches)
                throw new InvalidDataException($"DEC {number} already has a different parcel selection.");
            return $"{cmr}: reused DEC {number} with {members.Length} parcels.";
        }

        var linkedNumbers = allowReassignment ? new HashSet<string>(StringComparer.Ordinal) : await ReadLinkedNumbersAsync(cmr);
        var selected = (parcelNumbers.Length == 0
                ? parcels.Values.Where(parcel => allowReassignment || !linkedNumbers.Contains(parcel.Number))
                : parcelNumbers.Select(parcel => FindParcel(parcels, cmr, parcel)))
            .OrderBy(parcel => parcel.Number, StringComparer.Ordinal).ToArray();
        if (selected.Length == 0)
            throw new InvalidDataException($"No unlinked parcels in {cmr}.");
        if (!allowReassignment && selected.FirstOrDefault(parcel => linkedNumbers.Contains(parcel.Number)) is { } linked)
            throw new InvalidDataException($"Parcel {linked.Number} in {cmr} is already linked to a DEC. Use redeclare to reassign it.");

        var id = Guid.NewGuid();
        var xml = IndPostXml.BuildDeclaration(cmr, number, procedure,
            selected.Select(parcel => (parcel.Id, ReadSource(parcel, cmr))), decisionAt);
        await InsertDocumentAsync(id, DeclarationType, xml, number);
        await using var insert = Command("""
            INSERT dbo.ExpressCargoDeclarationList (DOCGID, AviaNum, RegNum, CustomsModeCode)
            VALUES (@id, @cmr, @number, @procedure);
            """, ("@id", id), ("@cmr", cmr), ("@number", number), ("@procedure", procedure));
        await insert.ExecuteNonQueryAsync();
        await using var link = Command("UPDATE dbo.IndPostList SET REESTRGID=@reference WHERE DOCGID=@id;",
            ("@reference", id.ToString("B")), ("@id", Guid.Empty));
        foreach (var parcel in selected)
        {
            link.Parameters["@id"].Value = parcel.Id;
            await link.ExecuteNonQueryAsync();
        }
        return $"{cmr}: created DEC {number} for {selected.Length} parcels.";
    }

    public async Task<string> DecideAsync(string cmr, string number, int code, string? parcelNumber, decimal? weight,
        DateTimeOffset? decisionAt = null)
    {
        var declaration = await FindDeclarationAsync(number);
        if (declaration is null || declaration.Cmr != cmr || declaration.Number != number)
            throw new InvalidDataException($"DEC {number} was not found in {cmr}.");

        if (weight.HasValue && parcelNumber is null)
            throw new InvalidDataException("Select one --parcel when overriding its weight.");
        var changed = IndPostXml.ApplyDecision(declaration.Xml, cmr, number, code, parcelNumber, weight,
            decisionAt ?? (clock ?? TimeProvider.System).GetLocalNow());
        if (changed.Updated == 0)
            return $"{cmr}: updated 0 of {changed.Selected} parcels for DEC {number}.";
        await UpdateDeclarationXmlAsync(declaration.Id, declaration.Xml!, changed.Xml, cmr, number);
        return $"{cmr}: updated {changed.Updated} of {changed.Selected} parcels for DEC {number}.";
    }

    internal async Task UpdateDeclarationXmlAsync(Guid id, byte[] original, byte[] edited, string cmr, string number)
    {
        await using var update = Command("""
            UPDATE dbo.Docs SET BLOB=@xml, DOCSIZE=@size, MODDATE=GETDATE()
            WHERE GID=@id AND DOCTYP='ExpressCargoDeclaration'
                AND DATALENGTH(BLOB)=DATALENGTH(@original)
                AND CONVERT(varbinary(max), BLOB)=@original;
            """, ("@size", edited.Length), ("@id", id));
        update.Parameters.Add("@xml", SqlDbType.VarBinary, -1).Value = edited;
        update.Parameters.Add("@original", SqlDbType.VarBinary, -1).Value = original;
        if (await update.ExecuteNonQueryAsync() != 1)
            throw new InvalidDataException($"DEC {number} in CMR {cmr}: Docs.BLOB record {id} changed since it was read; retry the command.");
    }

    private async Task<Dictionary<string, ParcelRow>> ReadParcelsAsync(string cmr, bool includeXml)
    {
        await using var command = Command("""
            SELECT p.Num, p.DOCGID, p.ALLWEIGHT, p.AVIANUM,
                CASE WHEN @includeXml=1 THEN CONVERT(varbinary(max), d.BLOB) END
            FROM dbo.IndPostList AS p
            LEFT JOIN dbo.Docs AS d ON p.DOCGID=d.GID AND d.DOCTYP='IndPost'
            WHERE TRIM(@whitespace FROM CONVERT(nvarchar(4000), p.AVIANUM))=@cmr;
            """, ("@includeXml", includeXml), ("@cmr", cmr));
        command.Parameters.Add("@whitespace", SqlDbType.NVarChar, SqlWhitespace.Length).Value = SqlWhitespace;
        await using var reader = await command.ExecuteReaderAsync();
        var result = new Dictionary<string, ParcelRow>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            if (reader.GetString(3).Trim() != cmr)
                continue;
            if (reader.IsDBNull(0))
                throw new InvalidDataException($"IndPost {reader.GetGuid(1)} in CMR {cmr} has a missing IndPostList.Num.");
            var number = reader.GetString(0).Trim();
            if (!result.TryAdd(number, new ParcelRow(number, reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4))))
                throw new InvalidDataException($"Parcel {number} is ambiguous in {cmr}.");
        }
        return result;
    }

    private async Task<DeclarationRow?> FindDeclarationAsync(string number)
    {
        await using var command = Command("""
            SELECT e.DOCGID, e.AviaNum, registration.Number, e.CustomsModeCode,
                CASE WHEN d.DOCTYP='ExpressCargoDeclaration' THEN CONVERT(varbinary(max), d.BLOB) END
            FROM dbo.ExpressCargoDeclarationList AS e
            LEFT JOIN dbo.Docs AS d ON e.DOCGID=d.GID
            CROSS APPLY (VALUES (COALESCE(
                NULLIF(TRIM(@whitespace FROM CONVERT(nvarchar(4000), e.RegNum)), N''),
                TRIM(@whitespace FROM CONVERT(nvarchar(4000), d.REGNUM))
            ))) AS registration(Number)
            WHERE registration.Number=@number;
            """, ("@number", number));
        command.Parameters.Add("@whitespace", SqlDbType.NVarChar, SqlWhitespace.Length).Value = SqlWhitespace;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        var result = new DeclarationRow(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2),
            reader.GetString(3).Trim(), reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4));
        if (await reader.ReadAsync())
            throw new InvalidDataException($"DEC {number} is ambiguous.");
        return result;
    }

    private async Task<HashSet<string>> ReadLinkedNumbersAsync(string cmr)
    {
        await using var command = Command("""
            SELECT e.DOCGID, e.AviaNum, d.BLOB
            FROM dbo.ExpressCargoDeclarationList AS e
            LEFT JOIN dbo.Docs AS d ON d.GID=e.DOCGID AND d.DOCTYP='ExpressCargoDeclaration'
            WHERE TRIM(@whitespace FROM CONVERT(nvarchar(4000), e.AviaNum))=@cmr;
            """, ("@cmr", cmr));
        command.Parameters.Add("@whitespace", SqlDbType.NVarChar, SqlWhitespace.Length).Value = SqlWhitespace;
        await using var reader = await command.ExecuteReaderAsync();
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            if (reader.GetString(1).Trim() != cmr)
                continue;
            var members = IndPostXml.ReadDeclarationMembers(reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2),
                cmr, reader.GetGuid(0).ToString());
            numbers.UnionWith(members.Keys);
        }
        return numbers;
    }

    private async Task InsertDocumentAsync(Guid id, string type, byte[] xml, string? registrationNumber = null)
    {
        await using var command = Command("""
            INSERT dbo.Docs (GID, DOCTYP, BLOB, DOCSIZE, REGNUM, CRDATE, MODDATE)
            VALUES (@id, @type, @xml, @size, @registration, GETDATE(), GETDATE());
            """, ("@id", id), ("@type", type), ("@size", xml.Length));
        command.Parameters.Add("@xml", SqlDbType.VarBinary, -1).Value = xml;
        command.Parameters.Add("@registration", SqlDbType.VarChar, 25).Value = (object?)registrationNumber ?? DBNull.Value;
        await command.ExecuteNonQueryAsync();
    }

    private SqlCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static ParcelRow FindParcel(Dictionary<string, ParcelRow> parcels, string cmr, string number) =>
        parcels.TryGetValue(number, out var parcel) && parcel.Number == number
            ? parcel : throw new InvalidDataException($"Parcel {number} was not found in {cmr}.");

    private static IndPost ReadSource(ParcelRow row, string cmr)
    {
        if (row.Xml is null)
            throw new InvalidDataException($"Parcel {row.Number} has no saved IndPost XML.");
        using var stream = new MemoryStream(row.Xml);
        var parcel = IndPostXml.ReadParcel(stream, cmr, row.Number);
        return parcel.Number == row.Number ? parcel
            : throw new InvalidDataException($"Saved XML does not match parcel {row.Number}.");
    }
}
