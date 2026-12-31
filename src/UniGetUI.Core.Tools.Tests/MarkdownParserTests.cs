namespace UniGetUI.Core.Tools.Tests;

public class MarkdownParserTests
{
    private static string Plain(MarkdownBlock block) => string.Concat(block.Inlines.Select(i => i.Text));

    [Fact]
    public void ParsesFluidCursorStyleChineseReleaseNotes()
    {
        const string notes = """
            ## 简体中文

            ### 全新五页式设置面板与交互升级
            - **五页清晰架构**：拆分为「指针 / 拖尾 / 动效 / 渲染 / 系统」（支持键盘 `1`-`5` 切页），小屏窗口（420 DIP）自适应排布不裁切。
            - **顶部预设栏 + 32 步多点撤销（Ctrl+Z）**：5 套内置预设与个人方案槽统一管理。
              - 嵌套项见 [发布页](https://github.com/lyfiiu/FluidCursor/releases)，~~旧说明~~已移除

            ### 修复
            1. 第一项修复
            2. 第二项修复

            ```powershell
            Write-Host "**not bold**"
            ```

            > 提示：请先阅读 [文档](https://example.com/docs)。
            """;

        var blocks = MarkdownParser.Parse(notes);

        Assert.Equal(MarkdownBlockKind.Heading, blocks[0].Kind);
        Assert.Equal(2, blocks[0].Level);
        Assert.Equal("简体中文", Plain(blocks[0]));

        Assert.Equal(MarkdownBlockKind.Heading, blocks[1].Kind);
        Assert.Equal(3, blocks[1].Level);
        Assert.Equal("全新五页式设置面板与交互升级", Plain(blocks[1]));

        var architecture = blocks[2];
        Assert.Equal(MarkdownBlockKind.ListItem, architecture.Kind);
        Assert.Equal("• ", architecture.Marker);
        Assert.Contains(architecture.Inlines, i => i.Text == "五页清晰架构" && i.Bold && i.Url is null);
        Assert.Contains(architecture.Inlines, i => i.Text == "1" && i.Code);
        Assert.Contains(architecture.Inlines, i => i.Text == "5" && i.Code);
        Assert.DoesNotContain("**", Plain(architecture));
        Assert.DoesNotContain("`", Plain(architecture));

        var preset = blocks[3];
        Assert.Equal(MarkdownBlockKind.ListItem, preset.Kind);
        Assert.Equal(0, preset.Level);
        Assert.Contains("Ctrl+Z", Plain(preset));
        Assert.DoesNotContain("**", Plain(preset));

        var nested = blocks[4];
        Assert.Equal(MarkdownBlockKind.ListItem, nested.Kind);
        Assert.Equal(1, nested.Level);
        Assert.Contains(nested.Inlines, i => i.Text == "发布页" && i.Url == "https://github.com/lyfiiu/FluidCursor/releases");
        Assert.Contains(nested.Inlines, i => i.Text == "旧说明" && i.Strikethrough);
        Assert.DoesNotContain("~~", Plain(nested));
        Assert.DoesNotContain("](", Plain(nested));

        Assert.Equal("修复", Plain(blocks[5]));
        Assert.Equal("1. ", blocks[6].Marker);
        Assert.Equal("2. ", blocks[7].Marker);

        Assert.Equal(MarkdownBlockKind.CodeBlock, blocks[8].Kind);
        Assert.Equal("Write-Host \"**not bold**\"", Plain(blocks[8]));
        Assert.DoesNotContain(blocks[8].Inlines, i => i.Bold);

        var quote = blocks[9];
        Assert.Equal(1, quote.QuoteDepth);
        Assert.Contains(quote.Inlines, i => i.Text == "文档" && i.Url == "https://example.com/docs");
        Assert.DoesNotContain(">", Plain(quote));
    }

    [Fact]
    public void ParsesEmphasisCodeAndLinksInsideOneParagraph()
    {
        var block = Assert.Single(MarkdownParser.Parse(
            "**bold** *italic* ***both*** ~~gone~~ `code` [link](https://example.com/a_(b) \"title\")"));

        Assert.Contains(block.Inlines, i => i.Text == "bold" && i.Bold && !i.Italic);
        Assert.Contains(block.Inlines, i => i.Text == "italic" && i.Italic && !i.Bold);
        Assert.Contains(block.Inlines, i => i.Text == "both" && i.Bold && i.Italic);
        Assert.Contains(block.Inlines, i => i.Text == "gone" && i.Strikethrough);
        Assert.Contains(block.Inlines, i => i.Text == "code" && i.Code);
        Assert.Contains(block.Inlines, i => i.Text == "link" && i.Url == "https://example.com/a_(b)");
        Assert.DoesNotContain("*", Plain(block));
        Assert.DoesNotContain("~~", Plain(block));
        Assert.DoesNotContain("`", Plain(block));
    }

    [Fact]
    public void OnlyHttpAndHttpsLinksBecomeClickable()
    {
        var block = Assert.Single(MarkdownParser.Parse(
            "[bad](javascript:alert(1)) [ok](https://example.com) [rel](./docs) [mail](mailto:a@example.com) "
            + "![alt](https://img.example/x.png) <https://auto.example> https://bare.example/path."));

        Assert.Contains(block.Inlines, i => i.Text.TrimStart().StartsWith("bad", StringComparison.Ordinal) && i.Url is null);
        Assert.Contains(block.Inlines, i => i.Text == "ok" && i.Url == "https://example.com");
        Assert.Contains("rel", Plain(block));
        Assert.Contains("mail", Plain(block));
        Assert.Contains(block.Inlines, i => i.Text == "alt" && i.Url == "https://img.example/x.png");
        Assert.Contains(block.Inlines, i => i.Text == "https://auto.example" && i.Url == "https://auto.example");
        Assert.Contains(block.Inlines, i => i.Text == "https://bare.example/path" && i.Url == "https://bare.example/path");
        Assert.DoesNotContain(block.Inlines, i => i.Url is not null && !i.Url.StartsWith("https://", StringComparison.Ordinal));
        Assert.True(MarkdownParser.IsSafeUrl("https://example.com/a"));
        Assert.True(MarkdownParser.IsSafeUrl("http://example.com"));
        Assert.False(MarkdownParser.IsSafeUrl("javascript:alert(1)"));
        Assert.False(MarkdownParser.IsSafeUrl("file:///C:/Windows/System32/cmd.exe"));
        Assert.False(MarkdownParser.IsSafeUrl("/relative"));
        Assert.False(MarkdownParser.IsSafeUrl(null));
    }

    [Fact]
    public void StripsHtmlCommentsAndTagsAndDecodesEntities()
    {
        var blocks = MarkdownParser.Parse("<!-- hidden --><p>Hello <b>world</b><br>next &amp; more</p>");

        string text = string.Join("\n", blocks.Select(Plain));
        Assert.Contains("Hello world", text);
        Assert.Contains("next & more", text);
        Assert.DoesNotContain("hidden", text);
        Assert.DoesNotContain("<p>", text);
        Assert.DoesNotContain("<b>", text);
        Assert.DoesNotContain("<!--", text);
    }

    [Fact]
    public void RendersSimpleTablesAsRowsWithStyledCells()
    {
        var blocks = MarkdownParser.Parse("""
            | Name | Value |
            | :--- | ---: |
            | **A** | `1` |
            | B | 2 |
            """);

        Assert.Equal(3, blocks.Count);
        Assert.All(blocks, b => Assert.Equal(MarkdownBlockKind.TableRow, b.Kind));
        Assert.True(blocks[0].HeaderRow);
        Assert.False(blocks[1].HeaderRow);
        Assert.Equal("Name", blocks[0].Cells![0][0].Text);
        Assert.Equal("Value", blocks[0].Cells![1][0].Text);
        Assert.True(blocks[1].Cells![0][0].Bold);
        Assert.True(blocks[1].Cells![1][0].Code);
        Assert.Equal("B", blocks[2].Cells![0][0].Text);
        Assert.Equal("2", blocks[2].Cells![1][0].Text);
    }

    [Fact]
    public void HandlesTaskListsNestedListsAndRules()
    {
        var blocks = MarkdownParser.Parse("""
            - [ ] todo item
            - [x] done item

            ---

            1. one
               - nested bullet
            """);

        Assert.Equal("☐ ", blocks[0].Marker);
        Assert.Equal("todo item", Plain(blocks[0]));
        Assert.Equal("☑ ", blocks[1].Marker);
        Assert.Equal("done item", Plain(blocks[1]));
        Assert.Equal(MarkdownBlockKind.Rule, blocks[2].Kind);
        Assert.Equal("1. ", blocks[3].Marker);
        Assert.Equal("• ", blocks[4].Marker);
        Assert.Equal(1, blocks[4].Level);
    }

    [Fact]
    public void LeavesUnclosedDelimitersAndSnakeCaseAlone()
    {
        var unclosed = Assert.Single(MarkdownParser.Parse("**open *text"));
        Assert.Equal("**open *text", Plain(unclosed));
        Assert.DoesNotContain(unclosed.Inlines, i => i.Bold || i.Italic);

        var snake = Assert.Single(MarkdownParser.Parse("use snake_case_name and _italic_ text"));
        Assert.Equal("use snake_case_name and italic text", Plain(snake));
        Assert.Contains(snake.Inlines, i => i.Text.Contains("snake_case_name") && !i.Italic);
        Assert.Contains(snake.Inlines, i => i.Text == "italic" && i.Italic);
    }

    [Fact]
    public void JoinsSoftWrappedLinesAndKeepsHardBreaks()
    {
        var block = Assert.Single(MarkdownParser.Parse("line one\nline two  \nline three\\\nline four"));
        Assert.Equal("line one line two\nline three\nline four", Plain(block));
    }

    [Fact]
    public void CapsOversizedInput()
    {
        var blocks = MarkdownParser.Parse(new string('a', MarkdownParser.MaxInputLength + 500));
        Assert.Equal(MarkdownParser.MaxInputLength, Plain(Assert.Single(blocks)).Length);
        Assert.Empty(MarkdownParser.Parse(null));
        Assert.Empty(MarkdownParser.Parse("   \n\n"));
    }
}
