using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using NewLife.Office.Excel;
using NewLife.Office.Ole2;
using NewLife.Office.Ppt;
using NewLife.Office.Word;

namespace NoteManager.Desktop.UiTests.Infrastructure;

internal static class AttachmentSamples
{
    public static (string Path, string Preview)[] CreateBatch(string folder)
    {
        string FilePath(string name) => Path.Combine(folder, name);

        var pdf = FilePath("User guide.PDF");
        File.Copy(Path.Combine(UiTestPaths.RepositoryRoot, "spikes", "AvaloniaPdfSpike", "Assets", "orbital-guide.pdf"), pdf);

        var doc = FilePath("Review.DOC");
        WriteLegacyWord(doc);
        var docx = FilePath("Brief.docx");
        using (var writer = new WordWriter())
        {
            writer.AppendParagraph("Project brief");
            writer.Save(docx);
        }

        var xls = FilePath("Forecast.xls");
        using (var writer = new BiffWriter())
        {
            writer.WriteRow(["Revenue forecast"]);
            writer.Save(xls);
        }

        var xlsx = FilePath("Budget.XLSX");
        using (var writer = new ExcelWriter(xlsx))
        {
            writer.WriteRow("Budget", ["Project budget"]);
            writer.Save();
        }

        var ppt = FilePath("Meeting.PPT");
        using (var writer = new PptWriter())
        {
            writer.AddSlide("Meeting agenda");
            writer.Save(ppt);
        }

        var pptx = FilePath("Results.pptx");
        using (var writer = new PptxWriter())
        {
            writer.AddSlide();
            writer.AddTextBox(0, "Yearly results", 1, 1, 12, 3, 18, false);
            writer.Save(pptx);
        }

        // Distinct sizes expose swapped image previews. Keep the drop order different from filename order.
        return
        [
            (doc, "Quarterly review"),
            (WriteImage(FilePath("Cover.JPG"), ImageFormat.Jpeg, 4), "Image ready · 4 × 5"),
            (xlsx, "Project budget"),
            (WriteImage(FilePath("Chart.pNg"), ImageFormat.Png, 6), "Image ready · 6 × 7"),
            (ppt, "Meeting agenda"),
            (pdf, "Interactive PDF ready"),
            (docx, "Project brief"),
            (WriteImage(FilePath("Photo.JPEG"), ImageFormat.Jpeg, 8), "Image ready · 8 × 9"),
            (xls, "Revenue forecast"),
            (WriteImage(FilePath("Animation.GIF"), ImageFormat.Gif, 10), "Image ready · 10 × 11"),
            (pptx, "Yearly results")
        ];
    }

    public static string WriteImage(string path, ImageFormat format, int width)
    {
        using var bitmap = new Bitmap(width, width + 1);
        bitmap.Save(path, format);
        return path;
    }

    public static void WriteLegacyWord(string path)
    {
        // A minimal single-piece DOC with the same layout as a Writer export.
        const string text = "Quarterly review\r";
        var word = new byte[3072];
        byte[] header = [0xec, 0xa5, 1, 1, 0x4d, 0x20, 9, 4, 0, 0, 0xf0, 0x12];
        header.CopyTo(word, 0);
        word[32] = 14;
        word[62] = 22;
        word[76] = (byte)text.Length;
        word[422] = 21;
        Encoding.Unicode.GetBytes(text + "Excluded content").CopyTo(word, 2048);
        using var document = new CfbDocument();
        document.PutStream("WordDocument", word);
        document.PutStream("1Table", [2, 16, 0, 0, 0, 0, 0, 0, 0, (byte)text.Length, 0, 0, 0, 80, 0, 0, 8, 0, 0, 0, 0]);
        document.Save(path);
    }
}
