using System.IO.Compression;
using System.Text;
using DocIntel.Worker.Extraction;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DocIntel.Worker.Tests;

public class TextExtractorTests
{
    private static string Extract(string fileName, byte[] bytes) => TextExtractor.Extract(new MemoryStream(bytes), fileName);

    private static string Extract(string fileName, string text) => Extract(fileName, Encoding.UTF8.GetBytes(text));

    public static byte[] Pdf(params string[] lines)
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var y = 750;
        foreach (var line in lines)
        {
            page.AddText(line, 12, new PdfPoint(40, y), font);
            y -= 20;
        }
        return builder.Build();
    }

    public static byte[] Odt(string contentXml)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("content.xml").Open());
            writer.Write(contentXml);
        }
        return buffer.ToArray();
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("notes.md")]
    [InlineData("notes.csv")]
    public void Plain_text_formats_are_read_as_utf8(string fileName)
    {
        Assert.Equal("Travel café\n\nclaims", Extract(fileName, "Travel   café\r\n\r\n\r\nclaims"));
    }

    [Fact]
    public void Runs_of_spaces_and_blank_lines_are_collapsed()
    {
        Assert.Equal("a b\n\nc", Extract("x.txt", "  a \t  b\n\n\n\n c  "));
    }

    [Fact]
    public void Html_keeps_the_text_and_drops_tags_scripts_and_styles()
    {
        var text = Extract("page.html",
            "<html><head><style>p{color:red}</style><script>alert('x')</script></head>" +
            "<body><h1>Expenses</h1><p>Claims &amp; receipts</p></body></html>");

        Assert.Contains("Expenses", text);
        Assert.Contains("Claims & receipts", text);
        Assert.DoesNotContain("alert", text);
        Assert.DoesNotContain("color", text);
        Assert.DoesNotContain("<", text);
    }

    [Fact]
    public void Xml_keeps_the_text_of_its_elements()
    {
        Assert.Equal("Leave policy\n25 days", Extract("policy.xml", "<policy><title>Leave policy</title><days>25 days</days></policy>"));
    }

    [Fact]
    public void Xml_with_a_dtd_is_refused_so_entities_cannot_expand()
    {
        var bomb = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;\">]><x>&b;</x>";

        var ex = Assert.Throws<ExtractionException>(() => Extract("bomb.xml", bomb));
        Assert.Equal("The file is not valid XML.", ex.Message);
    }

    [Fact]
    public void Json_is_indexed_as_written_once_it_parses()
    {
        Assert.Equal("{\"policy\": \"travel\"}", Extract("data.json", "{\"policy\": \"travel\"}"));
        Assert.Throws<ExtractionException>(() => Extract("data.json", "{\"policy\": "));
    }

    [Fact]
    public void Pdf_text_is_read_page_by_page()
    {
        var text = Extract("report.pdf", Pdf("Quarterly forecast", "Revenue grows"));

        Assert.Contains("Quarterly forecast", text);
        Assert.Contains("Revenue grows", text);
    }

    [Fact]
    public void A_damaged_pdf_fails_with_a_reason()
    {
        var ex = Assert.Throws<ExtractionException>(() => Extract("broken.pdf", "%PDF-1.7 this is not really a pdf"));
        Assert.Contains("could not be read as a PDF", ex.Message);
    }

    [Fact]
    public void A_pdf_with_no_text_fails_with_a_reason()
    {
        var ex = Assert.Throws<ExtractionException>(() => Extract("scan.pdf", Pdf()));
        Assert.Contains("no text", ex.Message);
    }

    [Fact]
    public void Odf_text_comes_from_its_paragraphs_and_headings()
    {
        var content = """
            <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0">
              <office:body><office:text>
                <text:h>Onboarding</text:h>
                <text:p>Day one: <text:span>laptop</text:span> and badge.</text:p>
              </office:text></office:body>
            </office:document-content>
            """;

        Assert.Equal("Onboarding\nDay one: laptop and badge.", Extract("guide.odt", Odt(content)));
    }

    [Fact]
    public void A_file_that_is_not_a_zip_fails_as_odf()
    {
        var ex = Assert.Throws<ExtractionException>(() => Extract("guide.odt", "plain text, not a zip"));
        Assert.Contains("OpenDocument", ex.Message);
    }

    [Fact]
    public void A_binary_file_named_txt_fails()
    {
        Assert.Throws<ExtractionException>(() => Extract("notes.txt", new byte[] { 0x00, 0xFF, 0xFE, 0x10, 0x80 }));
    }

    [Fact]
    public void An_empty_file_fails_as_having_no_text()
    {
        var ex = Assert.Throws<ExtractionException>(() => Extract("empty.md", "   \n\n "));
        Assert.Contains("no text", ex.Message);
    }

    [Fact]
    public void An_unknown_type_fails()
    {
        var ex = Assert.Throws<ExtractionException>(() => Extract("macro.docm", "x"));
        Assert.Contains(".docm", ex.Message);
    }
}
