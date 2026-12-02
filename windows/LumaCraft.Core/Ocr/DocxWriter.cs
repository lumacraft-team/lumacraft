using System.IO.Compression;
using System.Security;
using System.Text;

namespace LumaCraft.Core.Ocr;

/// <summary>
/// 生成最小可用的 Word .docx（Office Open XML）。不引入第三方文档库：
/// docx 本质是包含 document.xml 的 zip，Word/WPS 均可打开。
/// </summary>
public static class DocxWriter
{
    private const string ContentTypes = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
        </Types>
        """;

    private const string Relationships = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
        </Relationships>
        """;

    public static void Write(string path, string title, IReadOnlyList<string> paragraphs)
    {
        string directory = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(directory);

        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "[Content_Types].xml", ContentTypes);
                WriteEntry(archive, "_rels/.rels", Relationships);
                WriteEntry(archive, "word/document.xml", BuildDocument(title, paragraphs));
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时文件清理失败不影响已完成的文档。
            }
        }
    }

    private static string BuildDocument(string title, IReadOnlyList<string> paragraphs)
    {
        var builder = new StringBuilder(paragraphs.Count * 64 + 512);
        builder.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        builder.Append("""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
            """);

        if (!string.IsNullOrWhiteSpace(title))
        {
            builder.Append("<w:p><w:pPr><w:pStyle w:val=\"Title\"/></w:pPr><w:r><w:rPr><w:b/><w:sz w:val=\"32\"/></w:rPr><w:t xml:space=\"preserve\">");
            builder.Append(SecurityElement.Escape(title));
            builder.Append("</w:t></w:r></w:p>");
        }

        foreach (string paragraph in paragraphs)
        {
            builder.Append("<w:p><w:r><w:t xml:space=\"preserve\">");
            builder.Append(SecurityElement.Escape(paragraph));
            builder.Append("</w:t></w:r></w:p>");
        }

        builder.Append("""
            <w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440"/></w:sectPr>
            </w:body></w:document>
            """);
        return builder.ToString();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
