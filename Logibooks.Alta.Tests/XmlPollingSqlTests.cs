// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.Data;
using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Logibooks.Alta.Configuration;
using Logibooks.Alta.Database;
using Logibooks.Alta.DevTool;
using Microsoft.Data.SqlClient;

namespace Logibooks.Alta.Tests;

[TestFixture]
[NonParallelizable]
public sealed class XmlPollingSqlTests
{
    [Test]
    public async Task RestrictedReaderAndStandaloneWriterUseOnlyDeclarationXml()
    {
        var writerSettings = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_DEVTOOL_SQL_TEST_CONNECTION");
        var readerSettings = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_SQL_READER_TEST_CONNECTION");
        var adminSettings = Environment.GetEnvironmentVariable("LOGIBOOKS_ALTA_SQL_ADMIN_TEST_CONNECTION");
        if (new[] { writerSettings, readerSettings, adminSettings }.Any(string.IsNullOrWhiteSpace))
            Assert.Ignore("Set the DevTool writer, XML polling reader and admin SQL test connections for an isolated marked database.");
        var writerOptions = new SqlConnectionStringBuilder(writerSettings);
        foreach (var settings in new[] { readerSettings, adminSettings })
        {
            var options = new SqlConnectionStringBuilder(settings);
            Assert.That(options.DataSource, Is.EqualTo(writerOptions.DataSource));
            Assert.That(options.InitialCatalog, Is.EqualTo(writerOptions.InitialCatalog));
        }
        await using var admin = new SqlConnection(adminSettings);
        await admin.OpenAsync();
        await DevelopmentDatabase.RequireMarkerAsync(admin);
        await using var writer = new SqlConnection(writerSettings);
        await writer.OpenAsync();
        await DevelopmentDatabase.RequireMarkerAsync(writer);
        await using var reader = new SqlConnection(readerSettings);
        await reader.OpenAsync();
        Assert.That(new SqlConnectionStringBuilder(readerSettings).UserID, Is.Not.EqualTo(writerOptions.UserID));
        await using (var grants = new SqlCommand("""
            SELECT HAS_PERMS_BY_NAME('dbo.IndPostList','OBJECT','SELECT'),
                   HAS_PERMS_BY_NAME('dbo.Docs','OBJECT','UPDATE');
            """, reader))
        await using (var rows = await grants.ExecuteReaderAsync())
        {
            await rows.ReadAsync();
            Assert.That(rows.GetInt32(0), Is.Zero);
            Assert.That(rows.GetInt32(1), Is.Zero);
        }
        await using (var grants = new SqlCommand("""
            SELECT HAS_PERMS_BY_NAME('dbo.Docs','OBJECT','UPDATE','BLOB','COLUMN'),
                   HAS_PERMS_BY_NAME('dbo.IndPostList','OBJECT','UPDATE','DECISION','COLUMN'),
                   HAS_PERMS_BY_NAME('dbo.IndPostList','OBJECT','UPDATE','ALLWEIGHT','COLUMN');
            """, writer))
        await using (var rows = await grants.ExecuteReaderAsync())
        {
            await rows.ReadAsync();
            Assert.That(rows.GetInt32(0), Is.EqualTo(1));
            Assert.That(rows.GetInt32(1), Is.Zero);
            Assert.That(rows.GetInt32(2), Is.Zero);
        }

        // Revoking an object grant does not remove access inherited from the schema.
        await using var findReader = new SqlCommand("SELECT USER_NAME();", reader);
        var readerName = (string)(await findReader.ExecuteScalarAsync())!;
        try
        {
            await using var inherited = new SqlCommand("DECLARE @sql nvarchar(max)=N'GRANT SELECT ON SCHEMA::dbo TO ' + QUOTENAME(@name); EXEC(@sql);", admin);
            inherited.Parameters.AddWithValue("@name", readerName);
            await inherited.ExecuteNonQueryAsync();
            Assert.That(async () => await DevelopmentDatabase.CheckAccessAsync(new SqlConnectionStringBuilder(readerSettings),
                writerOptions.InitialCatalog, writer: false), Throws.TypeOf<SqlException>()
                .With.Property("Number").EqualTo(50005).And.Message.Contains("IndPostList"));
        }
        finally
        {
            await using var revoke = new SqlCommand("DECLARE @sql nvarchar(max)=N'REVOKE SELECT ON SCHEMA::dbo FROM ' + QUOTENAME(@name); EXEC(@sql);", admin);
            revoke.Parameters.AddWithValue("@name", readerName);
            await revoke.ExecuteNonQueryAsync();
        }
        await DevelopmentDatabase.CheckAccessAsync(new SqlConnectionStringBuilder(readerSettings), writerOptions.InitialCatalog, writer: false);

        var cmr = "XML" + Guid.NewGuid().ToString("N")[..12];
        var dec = "XML" + Guid.NewGuid().ToString("N")[..20];
        var xml = Encoding.UTF8.GetBytes($"""
            <AltaIndPost><AVIANUM>{cmr}</AVIANUM><NUM>00042</NUM><ALLWEIGHT>1.25</ALLWEIGHT>
            <GOODS><DESCR>Товар</DESCR><QTY>1</QTY><COST>2.50</COST></GOODS></AltaIndPost>
            """);
        try
        {
            using var input = new MemoryStream(xml);
            var parcel = IndPostXml.ReadParcel(input, cmr, "fixture");
            using var secondInput = new MemoryStream(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(xml).Replace("00042", "00043")));
            var secondParcel = IndPostXml.ReadParcel(secondInput, cmr, "second fixture");
            await DevelopmentStore.RunAsync(writerSettings!, async store =>
            {
                await store.ImportAsync(cmr, [parcel, secondParcel]);
                return await store.DeclareAsync(cmr, dec, "40", ["00042", "00043"], false);
            });
            // Committed fixtures are visible to AltaSqlSource's independent connection.
            var target = new RuntimeDatabaseTarget("isolated", readerSettings!);
            var before = await new AltaSqlSource().ReadAsync(target, [cmr], CancellationToken.None);
            var id = before.Registers.Single().Declarations.Single().Key;
            var time = NativeValues.DecisionAt("2026-12-10T12:30:00+03:00");
            var clock = new CountingClock(time);
            await using (var transaction = (SqlTransaction)await writer.BeginTransactionAsync())
            {
                await new DevelopmentStore(writer, transaction, clock).DecideAsync(cmr, dec, 11, null, null);
                await transaction.CommitAsync();
            }
            Assert.That(clock.Calls, Is.EqualTo(1));
            var read = await new AltaSqlSource().ReadAsync(target, [cmr], CancellationToken.None);
            Assert.That(read.DeclarationDetails[id].Shipments["00042"].Single().Shipment!.DecisionCode, Is.EqualTo(11));
            Assert.That(read.DeclarationDetails[id].Shipments.Values.SelectMany(s => s)
                .All(s => s.Shipment!.DecisionAt!.Value.EqualsExact(time)), Is.True);

            var document = XDocument.Parse(Encoding.UTF8.GetString(await Blob(admin, id)), LoadOptions.PreserveWhitespace);
            var original = document.Root!.Element("GoodsShipment_HouseShipment")!;
            var ghost = new XElement(original);
            ghost.Element("HouseWaybillDetails_PrDocumentNumber")!.Value = "ghost-no-IndPost";
            document.Root.Add(ghost);
            document.AddFirst(new XComment("Товар outside root"));
            document.Declaration = new XDeclaration("1.0", "windows-1251", null);
            var legacy = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetBytes(document.ToString());
            // ToString excludes the declaration; explicitly include it in the legacy byte fixture.
            legacy = [.. Encoding.ASCII.GetBytes("<?xml version=\"1.0\" encoding=\"windows-1251\"?>"), .. legacy];
            await using (var seed = new SqlCommand("UPDATE dbo.Docs SET BLOB=@xml, DOCSIZE=@size WHERE GID=@id;", admin))
            {
                seed.Parameters.Add("@xml", SqlDbType.VarBinary, -1).Value = legacy;
                seed.Parameters.AddWithValue("@size", legacy.Length);
                seed.Parameters.AddWithValue("@id", id);
                await seed.ExecuteNonQueryAsync();
            }
            var processOptions = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            var testAssembly = typeof(XmlPollingSqlTests).Assembly.Location;
            foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                         "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), typeof(IndPostXml).Assembly.Location,
                         "decide", "--cmr", cmr, "--dec", dec, "--code", "10", "--parcel", "ghost-no-IndPost",
                         "--weight-kg", "2.5", "--decision-at", "2026-12-10T13:30:00+03:00" })
                processOptions.ArgumentList.Add(argument);
            processOptions.Environment["ALTA_DEV_WRITER_CONNECTION_STRING"] = writerSettings;
            using var process = Process.Start(processOptions)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.That(process.ExitCode, Is.Zero, await errors);
            Assert.That(await output, Does.Contain("updated 1 of 1"));
            var saved = await Blob(admin, id);
            using var savedStream = new MemoryStream(saved);
            var savedDocument = XDocument.Load(savedStream);
            Assert.That(savedDocument.Declaration!.Encoding, Is.EqualTo("utf-8"));
            Assert.That(savedDocument.Nodes().OfType<XComment>().Single().Value, Is.EqualTo("Товар outside root"));
            read = await new AltaSqlSource().ReadAsync(target, [cmr], CancellationToken.None);
            Assert.That(read.DeclarationDetails[id].Shipments["ghost-no-IndPost"].Single().Shipment!.WeightKg, Is.EqualTo(2.5m));
            Assert.That(read.DeclarationDetails[id].Shipments["00042"].Single().Shipment!.DecisionCode, Is.EqualTo(11));
            await using (var check = new SqlCommand("""
                SELECT DOCSIZE FROM dbo.Docs WHERE GID=@id;
                SELECT DECISION, ALLWEIGHT FROM dbo.IndPostList WHERE AVIANUM=@cmr;
                UPDATE dbo.Docs SET MODDATE='2020-01-01' WHERE GID=@id;
                """, admin))
            {
                check.Parameters.AddWithValue("@id", id);
                check.Parameters.AddWithValue("@cmr", cmr);
                await using var rows = await check.ExecuteReaderAsync();
                await rows.ReadAsync();
                Assert.That(rows.GetInt32(0), Is.EqualTo(saved.Length));
                await rows.NextResultAsync();
                await rows.ReadAsync();
                Assert.That(rows.IsDBNull(0) || string.IsNullOrWhiteSpace(rows.GetString(0)), Is.True);
                Assert.That(rows.GetDouble(1), Is.EqualTo(1.25));
                while (await rows.NextResultAsync()) { }
            }
            Assert.That(await DevelopmentStore.RunAsync(writerSettings!, store => store.DecideAsync(cmr, dec, 10,
                "ghost-no-IndPost", 2.5m, NativeValues.DecisionAt("2026-12-10T13:30:00+03:00"))), Does.Contain("updated 0 of 1"));
            await using var modification = new SqlCommand("SELECT MODDATE FROM dbo.Docs WHERE GID=@id;", admin);
            modification.Parameters.AddWithValue("@id", id);
            Assert.That(await modification.ExecuteScalarAsync(), Is.EqualTo(new DateTime(2020, 1, 1)));

            // A native writer commits after DevTool's read but before its persistence boundary.
            var stale = await Blob(admin, id);
            var native = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(stale).Replace("<Design>10</Design>", "<Design>90</Design>", StringComparison.Ordinal));
            Assert.That(native.Length, Is.EqualTo(stale.Length));
            Assert.That(native, Is.Not.EqualTo(stale));
            await using (var nativeWrite = new SqlCommand("UPDATE dbo.Docs SET BLOB=@xml, DOCSIZE=@size, MODDATE='2021-01-01' WHERE GID=@id;", admin))
            {
                nativeWrite.Parameters.Add("@xml", SqlDbType.VarBinary, -1).Value = native;
                nativeWrite.Parameters.AddWithValue("@size", native.Length);
                nativeWrite.Parameters.AddWithValue("@id", id);
                await nativeWrite.ExecuteNonQueryAsync();
            }
            var staleEdit = IndPostXml.ApplyDecision(stale, cmr, dec, 90, "ghost-no-IndPost", null,
                NativeValues.DecisionAt("2026-12-10T14:30:00+03:00"));
            await using (var transaction = (SqlTransaction)await writer.BeginTransactionAsync())
            {
                var store = new DevelopmentStore(writer, transaction);
                Assert.That(async () => await store.UpdateDeclarationXmlAsync(id, stale, staleEdit.Xml, cmr, dec),
                    Throws.TypeOf<InvalidDataException>().With.Message.Contains("Docs.BLOB").And.Message.Contains("retry"));
                await transaction.RollbackAsync();
            }
            Assert.That(await Blob(admin, id), Is.EqualTo(native));
            Assert.That(await modification.ExecuteScalarAsync(), Is.EqualTo(new DateTime(2021, 1, 1)));

            // SQL binary equality ignores trailing zero padding; length is part of the guard.
            byte[] padded = [.. stale, 0];
            await using (var nativeWrite = new SqlCommand("UPDATE dbo.Docs SET BLOB=@xml, DOCSIZE=@size, MODDATE='2022-01-01' WHERE GID=@id;", admin))
            {
                nativeWrite.Parameters.Add("@xml", SqlDbType.VarBinary, -1).Value = padded;
                nativeWrite.Parameters.AddWithValue("@size", padded.Length);
                nativeWrite.Parameters.AddWithValue("@id", id);
                await nativeWrite.ExecuteNonQueryAsync();
            }
            await using (var transaction = (SqlTransaction)await writer.BeginTransactionAsync())
            {
                var store = new DevelopmentStore(writer, transaction);
                Assert.That(async () => await store.UpdateDeclarationXmlAsync(id, stale, staleEdit.Xml, cmr, dec),
                    Throws.TypeOf<InvalidDataException>().With.Message.Contains("Docs.BLOB"));
                await transaction.RollbackAsync();
            }
            Assert.That(await Blob(admin, id), Is.EqualTo(padded));
            Assert.That(await modification.ExecuteScalarAsync(), Is.EqualTo(new DateTime(2022, 1, 1)));
        }
        finally
        {
            await using var cleanup = new SqlCommand("""
                DECLARE @ids TABLE(id uniqueidentifier);
                INSERT @ids SELECT DOCGID FROM dbo.IndPostList WHERE AVIANUM=@cmr
                    UNION SELECT DOCGID FROM dbo.ExpressCargoDeclarationList WHERE AviaNum=@cmr;
                DELETE dbo.IndPostList WHERE AVIANUM=@cmr;
                DELETE dbo.ExpressCargoDeclarationList WHERE AviaNum=@cmr;
                DELETE dbo.Docs WHERE GID IN (SELECT id FROM @ids);
                """, admin);
            cleanup.Parameters.AddWithValue("@cmr", cmr);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private static async Task<byte[]> Blob(SqlConnection connection, Guid id)
    {
        await using var command = new SqlCommand("SELECT CONVERT(varbinary(max),BLOB) FROM dbo.Docs WHERE GID=@id;", connection);
        command.Parameters.AddWithValue("@id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private sealed class CountingClock(DateTimeOffset now) : TimeProvider
    {
        public int Calls { get; private set; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("XML test +03", TimeSpan.FromHours(3), "XML test +03", "XML test +03");
        public override DateTimeOffset GetUtcNow() { Calls++; return now.ToUniversalTime(); }
    }
}
