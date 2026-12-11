using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace DocIntel.Worker.Extraction;

/// <summary>
/// A file that cannot be turned into text. The message is shown to the author as the
/// reason the version failed (UC-28), so it says what is wrong in plain words.
/// </summary>
public sealed class ExtractionException(string reason, Exception? inner = null) : Exception(reason, inner);

/// <summary>
/// Turns a version's file into plain text for indexing. The accepted formats are the
/// ones the API takes at check-in (decision log, M1): pdf, txt, md, csv, html, xml,
/// json and the four ODF types. The file name's extension decides the reader.
/// </summary>
public static partial class TextExtractor
{
    public static string Extract(Stream content, string fileName)
    {
        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        var text = extension switch
        {
            "txt" or "md" or "csv" => ReadText(content),
            "json" => ReadJson(content),
            "xml" => ReadXml(content),
            "html" or "htm" => ReadHtml(content),
            "pdf" => ReadPdf(content),
            "odt" or "ods" or "odp" or "odg" => ReadOdf(content),
            _ => throw new ExtractionException($"Files of type .{extension} cannot be indexed."),
        };

        text = Normalise(text);
        if (text.Length == 0)
        {
            throw new ExtractionException("The file contains no text to index (it may be a scanned image).");
        }
        return text;
    }

    private static string ReadText(Stream content)
    {
        // Strict UTF-8 (a BOM is honoured): a binary file renamed .txt fails here.
        using var reader = new StreamReader(content, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        try
        {
            var text = reader.ReadToEnd();
            if (text.Contains('\0')) throw new ExtractionException("The file is not a text file.");
            return text;
        }
        catch (DecoderFallbackException ex)
        {
            throw new ExtractionException("The file is not valid UTF-8 text.", ex);
        }
    }

    // Keyword search works on the raw text; parsing only proves it is valid JSON.
    private static string ReadJson(Stream content)
    {
        var text = ReadText(content);
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ExtractionException("The file is not valid JSON.", ex);
        }
        return text;
    }

    private static string ReadXml(Stream content)
    {
        try
        {
            var doc = LoadXml(content);
            return string.Join('\n', doc.DescendantNodes().OfType<XText>().Select(t => t.Value));
        }
        catch (XmlException ex)
        {
            throw new ExtractionException("The file is not valid XML.", ex);
        }
    }

    private static string ReadHtml(Stream content)
    {
        var html = ReadText(content);
        html = ScriptOrStyle().Replace(html, " ");
        html = BlockBreak().Replace(html, "\n");
        html = Tag().Replace(html, " ");
        return WebUtility.HtmlDecode(html);
    }

    private static string ReadPdf(Stream content)
    {
        try
        {
            using var buffer = Buffer(content);
            using var pdf = PdfDocument.Open(buffer);
            var text = new StringBuilder();
            foreach (var page in pdf.GetPages())
            {
                text.AppendJoin(' ', page.GetWords().Select(w => w.Text));
                text.Append("\n\n");
            }
            return text.ToString();
        }
        catch (ExtractionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ExtractionException("The file could not be read as a PDF; it may be damaged or password-protected.", ex);
        }
    }

    // ODF files are zip archives; the text is in content.xml, one paragraph (text:p)
    // or heading (text:h) per line, including table cells and slide text.
    private static string ReadOdf(Stream content)
    {
        try
        {
            using var buffer = Buffer(content);
            using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
            var entry = zip.GetEntry("content.xml") ?? throw new ExtractionException("The file is not a valid OpenDocument file (no content.xml).");
            using var stream = entry.Open();
            var doc = LoadXml(stream);
            XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
            var lines = doc.Descendants().Where(e => e.Name == text + "p" || e.Name == text + "h").Select(e => e.Value);
            return string.Join('\n', lines);
        }
        catch (ExtractionException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new ExtractionException("The file could not be read as an OpenDocument file; it may be damaged.", ex);
        }
    }

    // Uploaded files are untrusted: no DTDs (entity expansion) and no external resolution.
    private static readonly XmlReaderSettings SafeXml = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 100_000_000,
    };

    private static XDocument LoadXml(Stream content)
    {
        using var reader = XmlReader.Create(content, SafeXml);
        return XDocument.Load(reader);
    }

    // PdfPig and ZipArchive need a seekable stream; a blob download stream is not.
    private static MemoryStream Buffer(Stream content)
    {
        var buffer = new MemoryStream();
        content.CopyTo(buffer);
        buffer.Position = 0;
        return buffer;
    }

    // Collapse runs of spaces and blank lines, keep paragraph breaks.
    private static string Normalise(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Spaces().Replace(text, " ");
        text = SpaceAroundBreak().Replace(text, "\n");
        text = BlankLines().Replace(text, "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyle();

    [GeneratedRegex(@"<(br|/p|/div|/li|/h[1-6]|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreak();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"[ \t\f\v ]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@" ?\n ?")]
    private static partial Regex SpaceAroundBreak();

    [GeneratedRegex(@"\n[ \n]*\n")]
    private static partial Regex BlankLines();
}
