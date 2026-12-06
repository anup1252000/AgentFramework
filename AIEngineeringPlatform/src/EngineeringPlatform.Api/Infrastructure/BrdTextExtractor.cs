using System.IO.Compression;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace EngineeringPlatform.Api.Infrastructure;

public interface IBrdTextExtractor
{
    Task<string> ExtractAsync(string fileName, string contentType, byte[] content, CancellationToken cancellationToken);
}

public sealed class BrdTextExtractor : IBrdTextExtractor
{
    private static readonly XNamespace WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public Task<string> ExtractAsync(string fileName, string contentType, byte[] content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var text = extension switch
        {
            ".md" or ".markdown" or ".txt" => new System.Text.UTF8Encoding(false, true).GetString(content),
            ".pdf" => ExtractPdf(content),
            ".docx" => ExtractDocx(content),
            _ => throw new InvalidDataException("Only PDF, DOCX and Markdown BRDs can be extracted.")
        };
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("The BRD contains no extractable text. Scanned PDFs require OCR before submission.");
        return Task.FromResult(text);
    }

    private static string ExtractPdf(byte[] content)
    {
        using var document = PdfDocument.Open(content);
        return string.Join(Environment.NewLine, document.GetPages().Select(page => page.Text));
    }

    private static string ExtractDocx(byte[] content)
    {
        using var stream = new MemoryStream(content, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var documentPart = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("The DOCX file is missing its main document part.");
        using var documentStream = documentPart.Open();
        var document = XDocument.Load(documentStream);
        return string.Join(Environment.NewLine,
            document.Descendants(WordNamespace + "p")
                .Select(paragraph => string.Concat(paragraph.Descendants(WordNamespace + "t").Select(text => text.Value)))
                .Where(paragraph => !string.IsNullOrWhiteSpace(paragraph)));
    }
}
