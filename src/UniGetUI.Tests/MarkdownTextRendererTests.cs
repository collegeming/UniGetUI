using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using UniGetUI.Avalonia.Views.Controls;

namespace UniGetUI.Tests;

public sealed class MarkdownTextRendererTests
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(MarkdownTextRendererTests).Assembly);

    [Fact]
    public Task RendersReleaseNotesWithoutRawMarkdownSyntaxAndKeepsLinksClickable() => _session.Dispatch(() =>
    {
        var text = new LinkTextBlock();
        var window = new Window { Width = 600, Height = 400, Content = text };
        window.Show();

        MarkdownTextRenderer.Append(
            text,
            "## 简体中文\n\n### 升级内容\n- **粗体** 与 `code` 项\n- 见 [发布页](https://github.com/lyfiiu/FluidCursor/releases)\n\n> 提示",
            Brushes.Blue,
            _ => { },
            Brushes.Gray);
        window.UpdateLayout();

        Assert.Contains("简体中文", text.FullPlainText);
        Assert.Contains("粗体 与 code 项", text.FullPlainText);
        Assert.Contains("见 发布页", text.FullPlainText);
        Assert.DoesNotContain("##", text.FullPlainText);
        Assert.DoesNotContain("**", text.FullPlainText);
        Assert.DoesNotContain("`", text.FullPlainText);
        Assert.DoesNotContain("[发布页]", text.FullPlainText);
        Assert.Contains("• ", text.FullPlainText);
        Assert.Contains("│ 提示", text.FullPlainText);

        var link = Assert.Single(text.Links);
        Assert.Equal("发布页", link.Text);
        Assert.Equal("https://github.com/lyfiiu/FluidCursor/releases", link.Url);

        window.Close();
        return Task.FromResult(true);
    }, CancellationToken.None);
}
