using System.Collections.Concurrent;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DevCtl.Core.Models;

namespace DevCtl.UI.Controls;

public partial class DeltaDiffViewer : UserControl
{
    private static readonly ConcurrentDictionary<string, Brush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private string _plainDiff = "";

    public DeltaDiffViewer()
    {
        InitializeComponent();
        ShowPlaceholder("Select any commit, changed file, or working-tree entry to inspect its diff via git-delta.");
    }

    public void ShowLoading(string title)
    {
        TxtTitle.Text = title;
        TxtSubtitle.Text = "Rendering diff…";
        SetSingleText("Loading git-delta diff…", "#7D7871");
    }

    public void ShowPlaceholder(string message)
    {
        TxtTitle.Text = "Inline Diff Viewer";
        TxtSubtitle.Text = "SecretRedactor Active";
        TxtEngine.Text = "git-delta";
        _plainDiff = "";
        SetSingleText(message, "#7D7871");
    }

    public void RenderDiff(string title, IReadOnlyList<AnsiLine> lines, bool usedDelta, string headerNote)
    {
        TxtTitle.Text = title;
        TxtSubtitle.Text = $"{lines.Count} lines · SecretRedactor Active";
        TxtEngine.Text = usedDelta ? "git-delta" : "unified";

        var plain = new StringBuilder();
        var doc = new FlowDocument
        {
            PageWidth = 1600,
            Background = GetBrush("#0E0D10"),
            FontFamily = DiffBox.FontFamily,
            FontSize = 11.5
        };

        var defaultFg = GetBrush("#E6E1DA");
        var para = new Paragraph { Margin = new Thickness(0), LineHeight = 18.5 };

        int maxLines = Math.Min(lines.Count, 1800);
        for (int i = 0; i < maxLines; i++)
        {
            var line = lines[i];
            plain.AppendLine(line.RawText);

            if (line.Spans.Count == 0)
            {
                para.Inlines.Add(new Run(" "));
            }
            else
            {
                foreach (var sp in line.Spans)
                {
                    var run = new Run(sp.Text)
                    {
                        Foreground = sp.ForegroundHex is not null ? GetBrush(sp.ForegroundHex) : defaultFg
                    };
                    if (sp.BackgroundHex is not null)
                        run.Background = GetBrush(sp.BackgroundHex);
                    if (sp.Bold)
                        run.FontWeight = FontWeights.SemiBold;
                    if (sp.Italic)
                        run.FontStyle = FontStyles.Italic;
                    if (sp.Dim && sp.ForegroundHex is null)
                        run.Foreground = GetBrush("#7D7871");
                    para.Inlines.Add(run);
                }
            }

            if (i < maxLines - 1)
                para.Inlines.Add(new LineBreak());
        }

        if (lines.Count > maxLines)
        {
            para.Inlines.Add(new LineBreak());
            para.Inlines.Add(new Run($"... ({lines.Count - maxLines} additional lines clipped for UI responsiveness)")
            {
                Foreground = GetBrush("#DA9F4E")
            });
        }

        doc.Blocks.Add(para);
        DiffBox.Document = doc;
        DiffBox.ScrollToHome();
        _plainDiff = plain.ToString();
    }

    private void SetSingleText(string msg, string hex)
    {
        var doc = new FlowDocument { PageWidth = 1000, Background = GetBrush("#0E0D10") };
        doc.Blocks.Add(new Paragraph(new Run(msg) { Foreground = GetBrush(hex), FontFamily = DiffBox.FontFamily, FontSize = 11.5 })
        {
            Margin = new Thickness(4)
        });
        DiffBox.Document = doc;
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_plainDiff))
            Clipboard.SetText(_plainDiff);
    }

    private static Brush GetBrush(string hex)
    {
        return BrushCache.GetOrAdd(hex, h =>
        {
            try
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h));
                b.Freeze();
                return b;
            }
            catch
            {
                return Brushes.Gainsboro;
            }
        });
    }
}
