using System.IO;
using System.Text;
using UglyToad.PdfPig;

namespace MemoPadCm6.Services;

/// <summary>
/// PDF 导入：用 PdfPig 抽取每页文字。扫描版 PDF（图片型）抽不出文字时，
/// 正文留空并在标题下注明，提示用户该文件需要 OCR。
/// </summary>
public static class PdfImporter
{
    public static EbookImport Import(string path)
    {
        var title = Path.GetFileNameWithoutExtension(path);
        string body;

        try
        {
            var sb = new StringBuilder();
            using var document = PdfDocument.Open(path);
            foreach (var page in document.GetPages())
            {
                var text = page.Text?.Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(text.Replace("\r\n", "\n").Replace('\r', '\n'));
            }

            body = sb.ToString();
            if (string.IsNullOrWhiteSpace(body))
                body = "（这份 PDF 是扫描/图片型，抽不出文字；如需入库请先 OCR。）";
        }
        catch (UglyToad.PdfPig.Core.PdfDocumentFormatException ex)
        {
            body = $"（这份 PDF 结构异常，无法解析：{ex.Message}）";
        }

        return new EbookImport(title, body);
    }
}
