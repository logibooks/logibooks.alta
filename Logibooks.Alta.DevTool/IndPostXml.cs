// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Logibooks.Alta.DevTool;

internal sealed record IndPost(string Cmr, string Number, decimal? WeightKg, XElement Document,
    IReadOnlyList<IndPostGoods> Goods);

internal sealed record IndPostGoods(string Description, decimal Quantity, decimal TotalCost, string? TnVed);

internal static class IndPostXml
{
    private const int MaxXmlCharacters = 32_000_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    static IndPostXml() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IReadOnlyList<IndPost> ReadExport(string path, string cmr)
    {
        using var file = File.OpenRead(path);
        if (Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            return [ReadParcel(file, cmr, Path.GetFileName(path))];
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Supply a Core .zip archive or an AltaIndPost .xml file.");

        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var parcels = new List<IndPost>();
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(entry => entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            var parcel = ReadParcel(stream, cmr, entry.FullName);
            if (!numbers.Add(parcel.Number))
                throw new InvalidDataException($"The export contains parcel {parcel.Number} more than once.");
            parcels.Add(parcel);
        }

        return parcels.Count > 0 ? parcels : throw new InvalidDataException("The archive contains no XML documents.");
    }

    public static IndPost ReadParcel(Stream stream, string cmr, string name)
    {
        try
        {
            // Core's StringWriter declares UTF-16 even though both download paths emit UTF-8.
            using var text = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            if (text.Peek() == '\uFEFF')
                text.Read();
            using var reader = XmlReader.Create(text, ReaderSettings());
            var document = XDocument.Load(reader).Root;
            if (document?.Name != "AltaIndPost")
                throw new InvalidDataException("Expected an AltaIndPost document.");

            var number = NativeValues.Required(Value(document, "NUM"), "NUM", 30);
            if (!string.Equals(cmr, Value(document, "AVIANUM"), StringComparison.Ordinal))
                throw new InvalidDataException("AVIANUM does not match the requested CMR.");
            var weight = Value(document, "ALLWEIGHT") is { } rawWeight ? NativeValues.Weight(rawWeight) : (decimal?)null;
            var goods = document.Elements("GOODS").Select(ReadGoods).ToArray();
            if (goods.Length == 0)
                throw new InvalidDataException("Expected at least one GOODS line.");
            return new IndPost(cmr, number, weight, document, goods);
        }
        catch (Exception exception) when (exception is XmlException or DecoderFallbackException or InvalidDataException)
        {
            throw new InvalidDataException($"{name}: {exception.Message}", exception);
        }
    }

    public static bool Equivalent(IndPost left, IndPost right)
    {
        var leftDocument = new XElement(left.Document);
        var rightDocument = new XElement(right.Document);
        leftDocument.Attribute("time")?.Remove();
        rightDocument.Attribute("time")?.Remove();
        return XNode.DeepEquals(leftDocument, rightDocument);
    }

    public static byte[] BuildDeclaration(string cmr, string number, string procedure,
        IEnumerable<(Guid Id, IndPost Parcel)> parcels, DateTimeOffset? decisionAt = null)
    {
        var root = new XElement("AltaExpressCargoDeclaration",
            new XElement("RegNum", number),
            new XElement("AviaNum", cmr),
            new XElement("CustomsModeCode", procedure),
            parcels.Select(parcel => new XElement("GoodsShipment_HouseShipment",
                new XElement("IndGid", parcel.Id.ToString("B")),
                new XElement("HouseWaybillDetails_PrDocumentNumber", parcel.Parcel.Number),
                parcel.Parcel.WeightKg is { } weight ? new XElement("UnifiedGrossWeightQuantity_GoodsQuantity", weight) : null,
                parcel.Parcel.WeightKg.HasValue ? new XElement("UnifiedGrossWeightQuantity_MeasureUnitQualifierCode", "166") : null,
                decisionAt is { } time ? new XElement("TaxBase_DecisionDate", time.ToString("o", CultureInfo.InvariantCulture)) : null,
                parcel.Parcel.Goods.Select(goods => new XElement("GoodsItemDetails",
                    new XElement("GoodsDescription", goods.Description),
                    goods.TnVed is null ? null : new XElement("GoodsTNVEDCode", goods.TnVed),
                    new XElement("SupplementaryQuantity_GoodsQuantity", goods.Quantity),
                    new XElement("CAValueAmount", new XElement("CurrencyQuantity", goods.TotalCost)))))));
        var bytes = Serialize(root);

        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, ReaderSettings());
        while (reader.Read()) { }
        return bytes;
    }

    public static IReadOnlyDictionary<string, string?> ReadDeclarationMembers(byte[]? xml, string cmr, string number)
        => DeclarationMembers(ReadDeclaration(xml, cmr, number).Root!, cmr, number);

    private static XDocument ReadDeclaration(byte[]? xml, string cmr, string number)
    {
        if (xml is null)
            throw new InvalidDataException($"DEC {number} in CMR {cmr} has no saved Docs.BLOB XML.");
        using var stream = new MemoryStream(xml);
        using var reader = XmlReader.Create(stream, ReaderSettings());
        XDocument document;
        try
        {
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException($"DEC {number} in CMR {cmr} has malformed Docs.BLOB XML (line {exception.LineNumber}, position {exception.LinePosition}).");
        }
        if (document.Root?.Name.LocalName != "AltaExpressCargoDeclaration")
            throw new InvalidDataException($"DEC {number} in CMR {cmr} requires an AltaExpressCargoDeclaration root in Docs.BLOB.");
        return document;
    }

    private static IReadOnlyDictionary<string, string?> DeclarationMembers(XElement root, string cmr, string number,
        bool allowRepeatedMembers = false)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var shipment in root.Elements().Where(element => element.Name.LocalName == "GoodsShipment_HouseShipment"))
        {
            var identifiers = shipment.Elements().Where(element => element.Name.LocalName == "HouseWaybillDetails_PrDocumentNumber").ToArray();
            if (identifiers.Length > 1)
                throw new InvalidDataException($"DEC {number} in CMR {cmr} has invalid HouseWaybillDetails_PrDocumentNumber (expected exactly one element per shipment).");
            var parcel = identifiers.FirstOrDefault()?.Value.Trim();
            if (string.IsNullOrEmpty(parcel))
                throw new InvalidDataException($"DEC {number} in CMR {cmr} has a missing HouseWaybillDetails_PrDocumentNumber.");
            var date = shipment.Elements().FirstOrDefault(element => element.Name.LocalName == "TaxBase_DecisionDate")?.Value.Trim();
            if (!result.TryAdd(parcel, date) && !allowRepeatedMembers)
                throw new InvalidDataException($"DEC {number} in CMR {cmr} has duplicate HouseWaybillDetails_PrDocumentNumber '{parcel}'.");
        }
        if (result.Count == 0)
            throw new InvalidDataException($"DEC {number} in CMR {cmr} has no GoodsShipment_HouseShipment elements in Docs.BLOB.");
        return result;
    }

    public static (byte[] Xml, int Updated, int Selected) ApplyDecision(byte[]? xml, string cmr, string number,
        int code, string? parcelNumber, decimal? weight, DateTimeOffset decisionAt)
    {
        NativeValues.Code(code.ToString(CultureInfo.InvariantCulture), "Design decision code");
        var document = ReadDeclaration(xml, cmr, number);
        var members = DeclarationMembers(document.Root!, cmr, number, allowRepeatedMembers: true);
        if (parcelNumber is not null && !members.ContainsKey(parcelNumber))
            throw new InvalidDataException($"DEC {number} in CMR {cmr} has no XML HouseWaybillDetails_PrDocumentNumber '{parcelNumber}'.");
        var selected = document.Root!.Elements().Where(element => element.Name.LocalName == "GoodsShipment_HouseShipment")
            .Where(element => parcelNumber is null || ValueByName(element, "HouseWaybillDetails_PrDocumentNumber") == parcelNumber).ToArray();
        var updated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shipment in selected)
        {
            var changed = Set("Design", code.ToString(CultureInfo.InvariantCulture), value =>
            {
                var separator = value.IndexOf('-');
                var digits = (separator < 0 ? value : value[..separator]).Trim();
                return digits.Length > 0 && digits.All(char.IsAsciiDigit) &&
                    int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var saved) && saved == code &&
                    (separator < 0 || !string.IsNullOrWhiteSpace(value[(separator + 1)..]));
            });
            changed |= Set("TaxBase_DecisionDate", decisionAt.ToString("o", CultureInfo.InvariantCulture), value =>
            {
                try { return NativeValues.DecisionAt(value).EqualsExact(decisionAt); }
                catch (InvalidDataException) { return false; }
            });
            if (weight is { } kilograms)
            {
                NativeValues.Weight(kilograms.ToString(CultureInfo.InvariantCulture));
                changed |= Set("UnifiedGrossWeightQuantity_GoodsQuantity", kilograms.ToString(CultureInfo.InvariantCulture),
                    value => NativeValues.IsExactDecimal(value, kilograms));
                changed |= Set("UnifiedGrossWeightQuantity_MeasureUnitQualifierCode", "166", value => value == "166");
            }
            if (changed) updated.Add(ValueByName(shipment, "HouseWaybillDetails_PrDocumentNumber")!);

            bool Set(string name, string value, Func<string, bool> equivalent)
            {
                var elements = shipment.Elements().Where(child => child.Name.LocalName == name).ToArray();
                if (elements.Length > 1)
                    throw new InvalidDataException($"DEC {number} in CMR {cmr}, parcel {ValueByName(shipment, "HouseWaybillDetails_PrDocumentNumber")}: invalid {name} (expected at most one element).");
                if (elements.Length == 1 && equivalent(elements[0].Value.Trim())) return false;
                if (elements.Length == 1)
                {
                    if (elements[0].HasElements)
                        throw new InvalidDataException($"DEC {number} in CMR {cmr}, parcel {ValueByName(shipment, "HouseWaybillDetails_PrDocumentNumber")}: invalid {name} (expected scalar text).");
                    var textNodes = elements[0].Nodes().OfType<XText>().ToArray();
                    if (textNodes.Length == 0) elements[0].AddFirst(new XText(value));
                    else
                    {
                        textNodes[0].ReplaceWith(new XText(value));
                        foreach (var text in textNodes.Skip(1)) text.Remove();
                    }
                }
                else shipment.Add(new XElement(shipment.Name.Namespace + name, value));
                return true;
            }
        }
        var selectedCount = selected.Select(shipment => ValueByName(shipment, "HouseWaybillDetails_PrDocumentNumber"))
            .Distinct(StringComparer.Ordinal).Count();
        if (updated.Count == 0) return (xml!, 0, selectedCount);
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Encoding = Utf8, Indent = false, NewLineHandling = NewLineHandling.Entitize
        }))
            document.Save(writer);
        return (output.ToArray(), updated.Count, selectedCount);
    }

    private static string? ValueByName(XElement element, string name) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value.Trim();

    public static void ValidateDecisionAt(IReadOnlyDictionary<string, string?> members, DateTimeOffset? decisionAt,
        string cmr, string number)
    {
        if (decisionAt is not { } expected)
            return;
        foreach (var (parcel, raw) in members)
        {
            DateTimeOffset saved;
            if (string.IsNullOrEmpty(raw))
                throw new InvalidDataException($"DEC {number} in CMR {cmr}, parcel {parcel}: missing saved XML TaxBase_DecisionDate.");
            try
            {
                saved = NativeValues.DecisionAt(raw);
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException($"DEC {number} in CMR {cmr}, parcel {parcel}: invalid XML TaxBase_DecisionDate (expected an ISO timestamp with offset).");
            }
            if (!saved.EqualsExact(expected))
                throw new InvalidDataException($"DEC {number} in CMR {cmr}, parcel {parcel}: different saved XML TaxBase_DecisionDate.");
        }
    }

    public static byte[] Serialize(XElement document)
    {
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = Utf8,
            NewLineHandling = NewLineHandling.Entitize
        }))
        {
            document.Save(writer);
        }
        return stream.ToArray();
    }

    private static IndPostGoods ReadGoods(XElement goods)
    {
        var description = goods.Element("DESCR")?.Value;
        if (string.IsNullOrWhiteSpace(description))
            throw new InvalidDataException("A GOODS line has no DESCR.");
        var quantity = NativeValues.Number(Value(goods, "QTY"), "QTY");
        if (quantity <= 0)
            throw new InvalidDataException("QTY must be positive.");
        var cost = NativeValues.Number(Value(goods, "COST"), "COST");
        if (cost < 0)
            throw new InvalidDataException("COST must be nonnegative.");
        return new(description, quantity, cost, Value(goods, "TNVED"));
    }

    private static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = MaxXmlCharacters
    };

    private static string? Value(XElement parent, XName name) => parent.Element(name)?.Value.Trim() is { Length: > 0 } value
        ? value
        : null;
}

internal static class NativeValues
{
    public static string XmlParcelNumber(string value) => value.Trim() is { Length: > 0 } number
        ? number : throw new InvalidDataException("XML HouseWaybillDetails_PrDocumentNumber must not be blank.");

    public static bool IsExactDecimal(string text, decimal expected)
    {
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) || value != expected)
            return false;
        // Match the runtime's lossless XML decimal interpretation rather than TryParse's rounding.
        var unsigned = text.TrimStart('+', '-');
        var dot = unsigned.IndexOf('.');
        var whole = (dot < 0 ? unsigned : unsigned[..dot]).TrimStart('0');
        var fraction = dot < 0 ? "" : unsigned[(dot + 1)..].TrimEnd('0');
        var canonical = whole.Length == 0 ? "0" : whole;
        if (fraction.Length != 0) canonical += "." + fraction;
        if (text.StartsWith('-') && canonical != "0") canonical = "-" + canonical;
        return canonical == value.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset DecisionAt(string value) =>
        value.Length > 19 && (value.EndsWith('Z') || value[^6] is '+' or '-') &&
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : throw new InvalidDataException("Invalid --decision-at: expected an ISO timestamp with an explicit offset, for example 2026-12-09T14:30:00+03:00.");

    private static readonly Encoding Cyrillic = CodePagesEncodingProvider.Instance.GetEncoding(1251,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public static string Required(string? input, string field, int maxLength)
    {
        if (input?.Trim() is not { Length: > 0 } value || value.Any(char.IsControl))
            throw new InvalidDataException($"{field} is required and must be a single value.");
        try
        {
            if (Cyrillic.GetByteCount(value) > maxLength)
                throw new InvalidDataException($"{field} exceeds its {maxLength}-byte Alta column.");
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidDataException($"{field} contains characters outside the Alta database code page.", exception);
        }
        return value;
    }

    public static decimal Number(string? value, string field) => decimal.TryParse(value, NumberStyles.Float,
        CultureInfo.InvariantCulture, out var number) ? number : throw new InvalidDataException($"Invalid {field}.");

    public static decimal Weight(string value)
    {
        var weight = Number(value, "weight");
        return weight is >= 0 and < 10_000_000
            ? weight
            : throw new InvalidDataException("Weight must be nonnegative and smaller than 10000000 kg.");
    }

    public static string Procedure(string value) => short.TryParse(value, NumberStyles.None,
        CultureInfo.InvariantCulture, out _)
        ? value
        : throw new InvalidDataException($"Procedure must be a number from 0 to {short.MaxValue}.");

    public static int Code(string value, string field) => int.TryParse(value, NumberStyles.None,
        CultureInfo.InvariantCulture, out var code) && code is >= 1 and <= 99
        ? code
        : throw new InvalidDataException($"{field} must be a number from 1 to 99.");
}
