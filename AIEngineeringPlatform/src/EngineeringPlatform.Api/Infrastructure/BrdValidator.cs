using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace EngineeringPlatform.Api.Infrastructure;

public static class BrdValidator
{
    private const string DocxContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsValid(string fileName, string contentType, byte[] content)
    {
        if (content.Length == 0 || string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255
            || fileName.Contains('/') || fileName.Contains('\\') || Path.GetFileName(fileName) != fileName
            || string.IsNullOrWhiteSpace(contentType))
            return false;

        var extension = Path.GetExtension(fileName);
        var type = contentType.Trim().ToLowerInvariant();
        if (type == "application/pdf")
            return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && IsPdf(content);
        if (type == DocxContentType)
            return extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) && IsDocx(content);
        if (type == "text/markdown")
            return (extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase)) && IsUtf8Text(content);
        if (type == "text/plain")
            return extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && IsUtf8Text(content);
        return false;
    }

    private static bool IsPdf(byte[] content)
    {
        if (!content.AsSpan().StartsWith("%PDF-"u8)) return false;
        return Encoding.ASCII.GetString(content).TrimEnd().EndsWith("%%EOF", StringComparison.Ordinal);
    }

    private static bool IsDocx(byte[] content)
    {
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var contentTypes = archive.GetEntry("[Content_Types].xml");
            var document = archive.GetEntry("word/document.xml");
            return contentTypes is not null && document is not null
                && HasRootElement(contentTypes, "Types")
                && HasRootElement(document, "document");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or XmlException or ArgumentException)
        {
            return false;
        }
    }

    private static bool HasRootElement(ZipArchiveEntry entry, string expectedRoot)
    {
        using var stream = entry.Open();
        return XDocument.Load(stream).Root?.Name.LocalName == expectedRoot;
    }

    private static bool IsUtf8Text(byte[] content)
    {
        try
        {
            var text = StrictUtf8.GetString(content);
            return !string.IsNullOrWhiteSpace(text) && !text.Contains('\0');
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
