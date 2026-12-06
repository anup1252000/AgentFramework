using System.IO.Compression;
using System.Text;
using EngineeringPlatform.Api.Infrastructure;

namespace EngineeringPlatform.WorkflowTests;

public sealed class PlatformTests
{
    [Theory]
    [InlineData("spec.md", "text/markdown")]
    [InlineData("spec.txt", "text/plain")]
    [InlineData("spec.pdf", "application/pdf")]
    [InlineData("spec.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    public void Valid_brd_types_are_accepted(string fileName, string contentType)
    {
        var bytes = contentType switch
        {
            "application/pdf" => "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n"u8.ToArray(),
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => CreateDocx(),
            _ => "# BRD"u8.ToArray()
        };

        Assert.True(BrdValidator.IsValid(fileName, contentType, bytes));
    }

    [Theory]
    [InlineData("spec.exe", "application/octet-stream")]
    [InlineData("spec.pdf", "application/pdf")]
    [InlineData("spec.md", "application/json")]
    [InlineData("spec.exe", "text/plain")]
    [InlineData("spec.docx", "application/pdf")]
    [InlineData("../spec.md", "text/markdown")]
    [InlineData("folder\\spec.md", "text/markdown")]
    public void Unsupported_or_malformed_brd_is_rejected(string fileName, string contentType)
    {
        var content = contentType == "application/pdf" ? "not-pdf"u8.ToArray() : "body"u8.ToArray();
        Assert.False(BrdValidator.IsValid(fileName, contentType, content));
    }

    [Fact]
    public void Pdf_without_eof_marker_is_rejected()
        => Assert.False(BrdValidator.IsValid("spec.pdf", "application/pdf", "%PDF-1.7\n"u8.ToArray()));

    [Fact]
    public void Docx_zip_without_document_part_is_rejected()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            archive.CreateEntry("[Content_Types].xml");

        Assert.False(BrdValidator.IsValid("spec.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", buffer.ToArray()));
    }

    private static byte[] CreateDocx()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
            WriteEntry(archive, "word/document.xml", "<document xmlns=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><body/></document>");
        }
        return buffer.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var stream = archive.CreateEntry(name).Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes);
    }
}
