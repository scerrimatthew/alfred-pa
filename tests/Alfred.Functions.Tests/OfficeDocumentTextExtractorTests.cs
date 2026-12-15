using System.Text;
using Alfred.Functions.Services.Pdf;
using Alfred.Functions.Tests.Support;
using Xunit;

namespace Alfred.Functions.Tests;

// Office attachments on the MySchool portal (the daily Literacy notes are .odt) are read
// straight from their zipped XML. These build real minimal packages in memory.
public class OfficeDocumentTextExtractorTests
{
    // ---------- OpenDocument text ----------

    private const string LiteracyNote = """
        <text:h text:outline-level="1">Literacy Purple</text:h>
        <text:p>Date: 14/12/2026</text:p>
        <text:list>
          <text:list-item><text:p>Read pages 10<text:s text:c="3"/>to 12</text:p></text:list-item>
          <text:list-item><text:p>Spelling: <text:span>cat</text:span>, hat</text:p></text:list-item>
        </text:list>
        <table:table>
          <table:table-row>
            <table:table-cell><text:p>Monday</text:p></table:table-cell>
            <table:table-cell><text:p>Phonics</text:p></table:table-cell>
          </table:table-row>
        </table:table>
        <text:p>Bring:<text:tab/>apron<text:line-break/>and crayons</text:p>
        <text:p>Homework due<text:note text:note-class="footnote"><text:note-citation>1</text:note-citation><text:note-body><text:p>Ask the teacher</text:p></text:note-body></text:note> Friday</text:p>
        <text:p/>
        <text:p>   </text:p>
        """;

    [Fact]
    public void Odt_LiteracyNote_OneLinePerParagraphInDocumentOrder()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(LiteracyNote), ".odt");

        Assert.Equal(
            "Literacy Purple\n" +
            "Date: 14/12/2026\n" +
            "Read pages 10   to 12\n" +
            "Spelling: cat, hat\n" +
            "Monday\n" +
            "Phonics\n" +
            "Bring:\tapron\nand crayons\n" +
            "Homework due Friday\n" +
            "Ask the teacher",
            text);
    }

    [Fact]
    public void Odt_FootnoteBody_IsItsOwnLineAndNeverInlinedOrDuplicated()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(LiteracyNote), ".odt");

        // The citation mark "1" isn't glued onto the sentence, and the note body appears once
        Assert.DoesNotContain("due1", text);
        Assert.Single(text.Split('\n'), l => l.Contains("Ask the teacher"));
    }

    [Theory]
    [InlineData("a<text:s/>b", "a b")]
    [InlineData("a<text:s text:c=\"5\"/>b", "a     b")]
    [InlineData("a<text:s text:c=\"many\"/>b", "a b")]
    [InlineData("a<text:s text:c=\"0\"/>b", "a b")]
    public void Odt_SpaceElement_ExpandsToItsCount(string paragraph, string expected)
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt($"<text:p>{paragraph}</text:p>"), ".odt");

        Assert.Equal(expected, text);
    }

    [Fact]
    public void Odt_SpaceElementCount_IsCappedSoAHugeCountCantBlowUpTheText()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p>a<text:s text:c=\"100000000\"/>b</text:p>"), ".odt");

        Assert.Equal("a" + new string(' ', 100) + "b", text);
    }

    [Fact]
    public void Odt_ParagraphDirectlyInsideAParagraph_IsReadOnceWithItsParent()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p>Outer <text:p>inner</text:p></text:p>"), ".odt");

        Assert.Equal("Outer inner", text);
    }

    [Fact]
    public void Odt_OnlyBlankParagraphs_GivesEmptyString()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p/><text:p> </text:p><text:h><text:tab/></text:h>"), ".odt");

        Assert.Equal(string.Empty, text);
    }

    [Fact]
    public void Odp_SlideTextBoxes_AreRead()
    {
        var bytes = OfficeDocs.Odp("""
            <draw:page draw:name="page1">
              <draw:frame><draw:text-box><text:p>Phonics week</text:p></draw:text-box></draw:frame>
            </draw:page>
            <draw:page draw:name="page2">
              <draw:frame><draw:text-box><text:p>Sounds: <text:span>sh</text:span>, ch</text:p></draw:text-box></draw:frame>
            </draw:page>
            """);

        Assert.Equal("Phonics week\nSounds: sh, ch", OfficeDocumentTextExtractor.ExtractText(bytes, ".odp"));
    }

    // ---------- Word ----------

    [Fact]
    public void Docx_TabStopDefinitionsAreNotTabs_ButRunTabsAndBreaksAre()
    {
        var bytes = OfficeDocs.Docx("""
            <w:p>
              <w:pPr><w:tabs><w:tab w:val="left" w:pos="720"/><w:tab w:val="right" w:pos="9000"/></w:tabs></w:pPr>
              <w:r><w:t>Name</w:t></w:r><w:r><w:tab/><w:t>Score</w:t></w:r>
            </w:p>
            <w:p><w:r><w:t>Line one</w:t><w:br/><w:t>Line two</w:t></w:r></w:p>
            <w:p/>
            <w:p><w:r><w:t xml:space="preserve">   </w:t></w:r></w:p>
            <w:tbl><w:tr>
              <w:tc><w:p><w:r><w:t>Cell A</w:t></w:r></w:p></w:tc>
              <w:tc><w:p><w:r><w:t xml:space="preserve">Cell </w:t></w:r><w:r><w:t>B</w:t></w:r></w:p></w:tc>
            </w:tr></w:tbl>
            """);

        Assert.Equal("Name\tScore\nLine one\nLine two\nCell A\nCell B", OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
    }

    // ---------- PowerPoint ----------

    [Fact]
    public void Pptx_SlidesAreReadInNumericOrder_NotZipOrAlphabetical()
    {
        var bytes = OfficeDocs.Zip(
            ("ppt/slides/slide10.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Ten</a:t></a:r></a:p>")),
            ("ppt/slides/slide2.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Two</a:t></a:r></a:p>")),
            ("ppt/slides/_rels/slide1.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>"),
            ("ppt/slideLayouts/slideLayout1.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Layout placeholder</a:t></a:r></a:p>")),
            ("ppt/slides/slide1.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Title</a:t></a:r><a:br/><a:r><a:t>Subtitle</a:t></a:r></a:p><a:p/>")));

        Assert.Equal("Title\nSubtitle\nTwo\nTen", OfficeDocumentTextExtractor.ExtractText(bytes, ".pptx"));
    }

    [Fact]
    public void Pptx_OversizedSlide_IsSkippedButOtherSlidesAreStillRead()
    {
        var padding = new string('x', (int)OfficeDocumentTextExtractor.MaxPartBytes);
        var bytes = OfficeDocs.Zip(
            ("ppt/slides/slide1.xml", OfficeDocs.Slide($"<!-- {padding} --><a:p><a:r><a:t>Bomb</a:t></a:r></a:p>")),
            ("ppt/slides/slide2.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Two</a:t></a:r></a:p>")));

        Assert.Equal("Two", OfficeDocumentTextExtractor.ExtractText(bytes, ".pptx"));
    }

    // ---------- whitespace and nesting ----------

    [Fact]
    public void Odt_SpaceBetweenTwoFormattedSpans_IsKept()
    {
        // LibreOffice puts the space between differently formatted words in its own text node
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p><text:span>Read</text:span> <text:span>pages</text:span> 10</text:p>"), ".odt");

        Assert.Equal("Read pages 10", text);
    }

    [Fact]
    public void Odt_WhitespaceRunsInsideAParagraph_CollapseToOneSpace()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p>a\n      b\t\t  c</text:p>"), ".odt");

        Assert.Equal("a b c", text);
    }

    [Fact]
    public void Odt_SpaceTabAndLineBreakElements_StillAddSpacingAfterCollapsing()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(
            "<text:p>Name<text:s text:c=\"3\"/>Age <text:tab/> Class<text:line-break/>\n   Bring   apron</text:p>"), ".odt");

        // Literal whitespace collapses within each text node; the elements' spacing survives intact
        Assert.Equal("Name   Age \t Class\n Bring apron", text);
    }

    [Fact]
    public void Odt_TextBoxAnchoredInAParagraph_IsReadInlineOnce()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(
            "<text:p>Caption <draw:frame><draw:text-box><text:p>Inside box</text:p></draw:text-box></draw:frame></text:p>"), ".odt");

        Assert.Equal("Caption Inside box", text);
    }

    [Fact]
    public void Odt_ParagraphNestedDeeplyInsideAHeading_IsReadInlineOnce()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(
            "<text:h>Week 3 <text:span><draw:frame><draw:text-box><text:list><text:list-item>" +
            "<text:p>Phonics</text:p></text:list-item></text:list></draw:text-box></draw:frame></text:span></text:h>" +
            "<text:p>Next</text:p>"), ".odt");

        Assert.Equal("Week 3 Phonics\nNext", text);
    }

    [Fact]
    public void Docx_TextBoxParagraphInsideAParagraph_IsReadInlineOnce()
    {
        var bytes = OfficeDocs.Docx(
            "<w:p><w:r><w:t xml:space=\"preserve\">Outer </w:t><w:pict><w:txbxContent>" +
            "<w:p><w:r><w:t>Boxed</w:t></w:r></w:p></w:txbxContent></w:pict></w:r></w:p>" +
            "<w:p><w:r><w:t>After</w:t></w:r></w:p>");

        Assert.Equal("Outer Boxed\nAfter", OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
    }

    private const string McNs = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    [Fact]
    public void Docx_AlternateContent_ReadsTheChoiceOnlyNotTheFallback()
    {
        var bytes = OfficeDocs.Zip(("word/document.xml",
            $"<w:document xmlns:w=\"{OfficeDocs.WordNs}\" xmlns:mc=\"{McNs}\"><w:body>" +
            "<w:p><w:r><w:t xml:space=\"preserve\">See </w:t></w:r><w:r><mc:AlternateContent>" +
            "<mc:Choice Requires=\"wps\"><w:drawing><w:txbxContent><w:p><w:r><w:t>Bring a hat</w:t></w:r></w:p></w:txbxContent></w:drawing></mc:Choice>" +
            "<mc:Fallback><w:pict><w:txbxContent><w:p><w:r><w:t>Bring a hat (fallback)</w:t></w:r></w:p></w:txbxContent></w:pict></mc:Fallback>" +
            "</mc:AlternateContent></w:r></w:p>" +
            "</w:body></w:document>"));

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".docx");

        Assert.Equal("See Bring a hat", text);
        Assert.DoesNotContain("fallback", text);
    }

    [Fact]
    public void Pptx_AlternateContent_ReadsTheChoiceOnly()
    {
        var slide = OfficeDocs.Slide(
            $"<a:p xmlns:mc=\"{McNs}\"><a:r><a:t>Title</a:t></a:r><mc:AlternateContent>" +
            "<mc:Choice Requires=\"a14\"><a:r><a:t> new</a:t></a:r></mc:Choice>" +
            "<mc:Fallback><a:r><a:t> old</a:t></a:r></mc:Fallback></mc:AlternateContent></a:p>");

        Assert.Equal("Title new", OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Zip(("ppt/slides/slide1.xml", slide)), ".pptx"));
    }

    [Fact]
    public void Pptx_ParagraphNestedInAParagraph_IsReadInlineOnce()
    {
        var slide = OfficeDocs.Slide("<a:p><a:r><a:t>Outer </a:t></a:r><a:p><a:r><a:t>inner</a:t></a:r></a:p></a:p>");

        Assert.Equal("Outer inner", OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Zip(("ppt/slides/slide1.xml", slide)), ".pptx"));
    }

    [Fact]
    public void Odt_WhitespaceCollapsesAcrossTextNodeBoundaries()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Odt("<text:p>Read <text:span> pages</text:span> <text:span> 6-9</text:span></text:p>"), ".odt");

        Assert.Equal("Read pages 6-9", text);
    }

    [Theory]
    [InlineData("a<text:s/> <text:span> b</text:span>", "a  b")]
    [InlineData("a <text:s text:c=\"2\"/> b", "a    b")]
    [InlineData("a <text:tab/> b", "a \t b")]
    [InlineData("a <text:line-break/> b", "a \n b")]
    public void Odt_SpacingElements_AreNeverMergedIntoACollapsedRun(string paragraph, string expected)
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt($"<text:p>{paragraph}</text:p>"), ".odt");

        Assert.Equal(expected, text);
    }

    // ---------- ODF tracked changes and comments ----------

    [Fact]
    public void Odt_TrackedDeletion_IsNotReadOnlyTheLiveTextIs()
    {
        var bytes = OfficeDocs.Odt("""
            <text:tracked-changes>
              <text:changed-region text:id="ct1">
                <text:deletion>
                  <office:change-info><dc:creator>T</dc:creator><dc:date>2026-12-14T08:00:00</dc:date></office:change-info>
                  <text:p>pages 1-5</text:p>
                </text:deletion>
              </text:changed-region>
            </text:tracked-changes>
            <text:p>Homework: <text:change text:change-id="ct1"/>pages 6-9</text:p>
            """);

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

        Assert.Equal("Homework: pages 6-9", text);
        Assert.DoesNotContain("1-5", text);
        Assert.DoesNotContain("2026-12-14", text);
    }

    [Fact]
    public void Odt_TrackedChangesMetInsideAParagraph_AreSkippedInline()
    {
        var bytes = OfficeDocs.Odt(
            "<text:p>Bring <text:tracked-changes><text:changed-region text:id=\"ct2\"><text:deletion>" +
            "<text:p>scissors</text:p></text:deletion></text:changed-region></text:tracked-changes>glue</text:p>");

        Assert.Equal("Bring glue", OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    [Fact]
    public void Odt_Comment_AuthorDateAndTextAreSkipped()
    {
        var bytes = OfficeDocs.Odt(
            "<text:p><office:annotation office:name=\"c1\"><dc:creator>T</dc:creator><dc:date>2026-12-14T09:30:00</dc:date>" +
            "<text:p>Remember to chase the slow readers</text:p></office:annotation>Homework: pages 6-9" +
            "<office:annotation-end office:name=\"c1\"/></text:p>");

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

        Assert.Equal("Homework: pages 6-9", text);
    }

    [Fact]
    public void Odt_CommentOutsideAParagraph_IsNotReadAsItsOwnLine()
    {
        var bytes = OfficeDocs.Odt(
            "<table:table><table:table-row><table:table-cell>" +
            "<office:annotation><dc:creator>T</dc:creator><text:p>Cell comment</text:p></office:annotation>" +
            "<text:p>Spelling test Friday</text:p></table:table-cell></table:table-row></table:table>");

        Assert.Equal("Spelling test Friday", OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    // ---------- budgets ----------

    [Fact]
    public void Budgets_HaveTheReviewedValues()
    {
        Assert.Equal(8L * 1024 * 1024, OfficeDocumentTextExtractor.MaxPartBytes);
        Assert.Equal(16L * 1024 * 1024, OfficeDocumentTextExtractor.MaxTotalBytes);
        Assert.Equal(200, OfficeDocumentTextExtractor.MaxParts);
        Assert.Equal(50_000, OfficeDocumentTextExtractor.MaxOutputChars);
        Assert.Equal(128, OfficeDocumentTextExtractor.MaxElementDepth);
        Assert.Equal("\n[…document truncated]", OfficeDocumentTextExtractor.TruncationMarker);
    }

    [Fact]
    public void Pptx_TotalSizeBudget_StopsReadingButKeepsEarlierSlides()
    {
        // Each slide is under the per-part cap, but three of them exceed the total budget.
        // Highly compressible padding keeps the zip itself small.
        var padding = new string('x', (int)(OfficeDocumentTextExtractor.MaxTotalBytes * 2 / 5)); // 40% of the budget
        string Big(string word) => OfficeDocs.Slide($"<!-- {padding} --><a:p><a:r><a:t>{word}</a:t></a:r></a:p>");
        var bytes = OfficeDocs.Zip(
            ("ppt/slides/slide1.xml", Big("One")),
            ("ppt/slides/slide2.xml", Big("Two")),
            ("ppt/slides/slide3.xml", Big("Three")),
            // Tiny, and would fit on its own — but reading has stopped
            ("ppt/slides/slide4.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Four</a:t></a:r></a:p>")));

        Assert.Equal("One\nTwo", OfficeDocumentTextExtractor.ExtractText(bytes, ".pptx"));
    }

    [Fact]
    public void Pptx_PartCountBudget_StopsAfterMaxPartsSlides()
    {
        var max = OfficeDocumentTextExtractor.MaxParts;
        var slides = Enumerable.Range(1, max + 5)
            .Select(i => ($"ppt/slides/slide{i}.xml", OfficeDocs.Slide($"<a:p><a:r><a:t>S{i}</a:t></a:r></a:p>")))
            .ToArray();

        var lines = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Zip(slides), ".pptx").Split('\n');

        Assert.Equal(Enumerable.Range(1, max).Select(i => $"S{i}"), lines);
    }

    [Fact]
    public void Output_OverTheCharacterBudget_IsCutAndMarked()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        var bytes = OfficeDocs.Docx($"<w:p><w:r><w:t>{new string('a', max + 10_000)}</w:t></w:r></w:p><w:p><w:r><w:t>Tail</w:t></w:r></w:p>");

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".docx");

        Assert.Equal(max + OfficeDocumentTextExtractor.TruncationMarker.Length, text.Length);
        Assert.Equal(new string('a', max) + OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.DoesNotContain("Tail", text);
    }

    [Fact]
    public void Output_CutAtALineBreak_DropsTheTrailingWhitespaceBeforeTheMarker()
    {
        // 49 chars + "\n" per line: the cut lands exactly on a newline, which is trimmed
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        var line = new string('b', 49);
        var lineCount = max / 50 + 10;
        var paragraphs = string.Concat(Enumerable.Repeat($"<w:p><w:r><w:t>{line}</w:t></w:r></w:p>", lineCount));
        var full = string.Join("\n", Enumerable.Repeat(line, lineCount));

        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Docx(paragraphs), ".docx");

        Assert.Equal(full[..max].TrimEnd() + OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.Equal(max - 1 + OfficeDocumentTextExtractor.TruncationMarker.Length, text.Length);
    }

    [Fact]
    public void Output_ExactlyAtTheCharacterBudget_IsNotTruncated()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        var exact = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Docx($"<w:p><w:r><w:t>{new string('c', max)}</w:t></w:r></w:p>"), ".docx");
        var oneOver = OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Docx($"<w:p><w:r><w:t>{new string('c', max + 1)}</w:t></w:r></w:p>"), ".docx");

        Assert.Equal(new string('c', max), exact);
        Assert.EndsWith(OfficeDocumentTextExtractor.TruncationMarker, oneOver);
        Assert.Equal(max + OfficeDocumentTextExtractor.TruncationMarker.Length, oneOver.Length);
    }

    [Fact]
    public void Output_SmallDocument_IsNotTruncated()
    {
        var text = OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt(LiteracyNote), ".odt");

        Assert.DoesNotContain("truncated", text);
        Assert.EndsWith("Ask the teacher", text);
    }

    // ---------- nesting depth guard ----------

    private static string Nest(string open, string close, int levels, string inner) =>
        string.Concat(Enumerable.Repeat(open, levels)) + inner + string.Concat(Enumerable.Repeat(close, levels));

    // In an .odt from OfficeDocs.Odt, the root is depth 0, office:body 1, office:text 2, text:p 3;
    // text inside a paragraph wrapped in N spans sits at depth 4 + N
    private const int OdtParagraphTextDepth = 4;

    [Fact]
    public void Odt_ThousandsOfNestedSpans_GivesEmptyQuicklyWithoutCrashing()
    {
        var bytes = OfficeDocs.Odt("<text:p>" + Nest("<text:span>", "</text:span>", 5_000, "deep") + "</text:p><text:p>Shallow</text:p>");
        Assert.True(bytes.Length < 64 * 1024); // a tiny file

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");
        stopwatch.Stop();

        // The whole part is skipped — its shallow paragraphs too
        Assert.Equal(string.Empty, text);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public void Docx_DeeplyNestedRunText_GivesEmptyWithoutCrashing()
    {
        var bytes = OfficeDocs.Docx(
            "<w:p><w:r><w:t>" + Nest("<w:sdtContent>", "</w:sdtContent>", 6_000, "deep") + "</w:t></w:r></w:p>");

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
    }

    [Fact]
    public void Odt_DeepestNodeExactlyAtTheLimit_IsStillRead()
    {
        var spans = OfficeDocumentTextExtractor.MaxElementDepth - OdtParagraphTextDepth; // text at depth == limit
        var bytes = OfficeDocs.Odt("<text:p>" + Nest("<text:span>", "</text:span>", spans, "just fits") + "</text:p><text:p>Next</text:p>");

        Assert.Equal("just fits\nNext", OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    [Fact]
    public void Odt_DeepestNodeOneLevelPastTheLimit_IsSkipped()
    {
        var spans = OfficeDocumentTextExtractor.MaxElementDepth - OdtParagraphTextDepth + 1; // text at depth limit + 1
        var bytes = OfficeDocs.Odt("<text:p>" + Nest("<text:span>", "</text:span>", spans, "too deep") + "</text:p><text:p>Next</text:p>");

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    [Fact]
    public void Pptx_TooDeepSlide_IsSkippedWhileTheOtherSlidesAreRead()
    {
        var deep = OfficeDocs.Slide("<a:p><a:r><a:t>Hidden</a:t></a:r>" +
            Nest("<a:r>", "</a:r>", 5_000, "") + "</a:p>");
        var bytes = OfficeDocs.Zip(
            ("ppt/slides/slide1.xml", OfficeDocs.Slide("<a:p><a:r><a:t>One</a:t></a:r></a:p>")),
            ("ppt/slides/slide2.xml", deep),
            ("ppt/slides/slide3.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Three</a:t></a:r></a:p>")));

        Assert.Equal("One\nThree", OfficeDocumentTextExtractor.ExtractText(bytes, ".pptx"));
    }

    [Fact]
    public void Odp_GroupsNestedTwoHundredDeepAroundParagraphs_AreRejectedQuickly()
    {
        // Every level carries a paragraph as well as the next group: deep and wide
        const string level = "<draw:g><draw:frame><draw:text-box><text:p>Item</text:p></draw:text-box></draw:frame>";
        var bytes = OfficeDocs.Odp("<draw:page>" + Nest(level, "</draw:g>", 200, "") + "</draw:page>");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odp");
        stopwatch.Stop();

        Assert.Equal(string.Empty, text);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public void Odp_GroupsNestedWithinTheLimit_AreRead()
    {
        // Control for the test above: the same shape, shallow enough, is read in full
        const string level = "<draw:g><draw:frame><draw:text-box><text:p>Item</text:p></draw:text-box></draw:frame>";
        var bytes = OfficeDocs.Odp("<draw:page>" + Nest(level, "</draw:g>", 10, "") + "</draw:page>");

        Assert.Equal(string.Join("\n", Enumerable.Repeat("Item", 10)), OfficeDocumentTextExtractor.ExtractText(bytes, ".odp"));
    }

    // ---------- docx/pptx run walk ----------

    [Fact]
    public void Docx_NestedTextElement_EachTextNodeIsReadOnce()
    {
        var bytes = OfficeDocs.Docx("<w:p><w:r><w:t>a<w:t>b</w:t></w:t></w:r></w:p>");

        Assert.Equal("ab", OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
    }

    [Fact]
    public void Pptx_NestedTextElement_EachTextNodeIsReadOnce()
    {
        var slide = OfficeDocs.Slide("<a:p><a:r><a:t>a<a:t>b</a:t></a:t></a:r></a:p>");

        Assert.Equal("ab", OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Zip(("ppt/slides/slide1.xml", slide)), ".pptx"));
    }

    [Fact]
    public void Docx_HundredNestedTextElements_TextAppearsOnceNotOncePerLevel()
    {
        const string payload = "Bring a packed lunch on Friday.";
        var bytes = OfficeDocs.Docx("<w:p><w:r>" + Nest("<w:t>", "</w:t>", 100, payload) + "</w:r></w:p>");

        Assert.Equal(payload, OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
    }

    [Fact]
    public void Docx_HundredNestedTextElementsAroundALargeText_IsCutAtTheBudgetQuickly()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        var large = string.Concat(Enumerable.Range(0, 30_000).Select(i => $"{i:D6}|")); // 210,000 chars, no whitespace
        var bytes = OfficeDocs.Docx("<w:p><w:r>" + Nest("<w:t>", "</w:t>", 100, large) + "</w:r></w:p>");
        Assert.True(bytes.Length < 512 * 1024);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".docx");
        stopwatch.Stop();

        Assert.Equal(large[..max] + OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
    }

    // 7-char tokens "w00042|", one per run/span, with no whitespace to trim at the cut
    private static string Token(int i) => $"w{i:D5}|";

    [Fact]
    public void Odt_SingleParagraphFarOverTheBudget_IsExactlyTheBudgetPlusTheMarker()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        const int count = 30_000; // ~210,000 chars in one paragraph
        var bytes = OfficeDocs.Odt("<text:p>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<text:span>{Token(i)}</text:span>")) + "</text:p>");
        var full = string.Concat(Enumerable.Range(0, count).Select(Token));

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

        Assert.Equal(full[..max] + OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.Equal(max + OfficeDocumentTextExtractor.TruncationMarker.Length, text.Length);
    }

    [Fact]
    public void Docx_SingleParagraphFarOverTheBudget_IsExactlyTheBudgetPlusTheMarker()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        const int count = 30_000;
        var bytes = OfficeDocs.Docx("<w:p>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<w:r><w:t xml:space=\"preserve\">{Token(i)}</w:t></w:r>")) + "</w:p>");
        var full = string.Concat(Enumerable.Range(0, count).Select(Token));

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".docx");

        Assert.Equal(full[..max] + OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.Equal(max + OfficeDocumentTextExtractor.TruncationMarker.Length, text.Length);
    }

    // Space-separated 7-char tokens "w00042 ": the paragraph walk stops at 50,001 chars on a
    // trailing space, which the paragraph trim removes — the text is cut but only 50,000 long
    private static string SpacedToken(int i) => $"w{i:D5} ";

    [Fact]
    public void Odt_ParagraphCutOnASpace_StillGetsTheTruncationMarker()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        const int count = 30_000;
        var bytes = OfficeDocs.Odt("<text:p>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<text:span>{SpacedToken(i)}</text:span>")) + "</text:p>");
        var full = string.Concat(Enumerable.Range(0, count).Select(SpacedToken));

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

        Assert.EndsWith(OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.Equal(full[..max].TrimEnd() + OfficeDocumentTextExtractor.TruncationMarker, text);
    }

    [Fact]
    public void Docx_ParagraphCutOnASpace_StillGetsTheTruncationMarker()
    {
        var max = OfficeDocumentTextExtractor.MaxOutputChars;
        const int count = 30_000;
        var bytes = OfficeDocs.Docx("<w:p>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<w:r><w:t xml:space=\"preserve\">{SpacedToken(i)}</w:t></w:r>")) + "</w:p>");
        var full = string.Concat(Enumerable.Range(0, count).Select(SpacedToken));

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".docx");

        Assert.EndsWith(OfficeDocumentTextExtractor.TruncationMarker, text);
        Assert.Equal(full[..max].TrimEnd() + OfficeDocumentTextExtractor.TruncationMarker, text);
    }

    // ---------- extensions ----------

    [Theory]
    [InlineData(".ODT")]
    [InlineData(".Odt")]
    public void ExtractText_ExtensionIsCaseInsensitive_Odt(string extension) =>
        Assert.Equal("Hello", OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt("<text:p>Hello</text:p>"), extension));

    [Fact]
    public void ExtractText_ExtensionIsCaseInsensitive_DocxAndPptx()
    {
        Assert.Equal("Word", OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Docx("<w:p><w:r><w:t>Word</w:t></w:r></w:p>"), ".DOCX"));
        Assert.Equal("Slide", OfficeDocumentTextExtractor.ExtractText(
            OfficeDocs.Zip(("ppt/slides/slide1.xml", OfficeDocs.Slide("<a:p><a:r><a:t>Slide</a:t></a:r></a:p>"))), ".PpTx"));
    }

    [Theory]
    [InlineData(".xlsx")]
    [InlineData(".pdf")]
    [InlineData(".zip")]
    [InlineData("odt")]
    [InlineData("")]
    public void ExtractText_UnsupportedExtension_GivesEmptyEvenForAReadableDocument(string extension) =>
        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(OfficeDocs.Odt("<text:p>Hello</text:p>"), extension));

    [Theory]
    [InlineData(".odt", true)]
    [InlineData(".ODP", true)]
    [InlineData(".docx", true)]
    [InlineData(".Pptx", true)]
    [InlineData("odt", false)]
    [InlineData(".doc", false)]
    [InlineData(".xlsx", false)]
    [InlineData(".pdf", false)]
    [InlineData("", false)]
    public void IsSupported_MatchesTheFourFormatsCaseInsensitively(string extension, bool expected) =>
        Assert.Equal(expected, OfficeDocumentTextExtractor.IsSupported(extension));

    [Fact]
    public void SupportedExtensions_AreExactlyTheFourOfficeFormats() =>
        Assert.Equal([".docx", ".odp", ".odt", ".pptx"], OfficeDocumentTextExtractor.SupportedExtensions.OrderBy(e => e, StringComparer.Ordinal));

    // ---------- bad input ----------

    [Fact]
    public void ExtractText_NonZipBytes_GivesEmpty()
    {
        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(Encoding.ASCII.GetBytes("%PDF-1.4 not a zip at all"), ".odt"));
        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText([], ".docx"));
    }

    [Fact]
    public void ExtractText_TruncatedZip_GivesEmpty()
    {
        var bytes = OfficeDocs.Odt("<text:p>Hello</text:p>");

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes[..(bytes.Length / 2)], ".odt"));
    }

    [Fact]
    public void ExtractText_CorruptCompressedPart_GivesEmpty()
    {
        var bytes = OfficeDocs.Odt("<text:p>" + string.Concat(Enumerable.Range(0, 200).Select(i => $"word{i} ")) + "</text:p>");
        // Scramble the deflate stream of content.xml (the second entry's data) without touching
        // the central directory, so the archive opens but the part can't be inflated
        var name = Encoding.ASCII.GetBytes("content.xml");
        var nameAt = bytes.AsSpan().IndexOf(name); // first hit = the local file header
        Assert.True(nameAt > 0);
        var dataAt = nameAt + name.Length; // no extra field: the deflate stream starts right after the name
        for (var i = dataAt; i < dataAt + 64; i++)
            bytes[i] = 0xFF;

        var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

        Assert.Equal(string.Empty, text);
    }

    [Theory]
    [InlineData(".odt")]
    [InlineData(".odp")]
    [InlineData(".docx")]
    [InlineData(".pptx")]
    public void ExtractText_MissingContentPart_GivesEmpty(string extension)
    {
        var bytes = OfficeDocs.Zip(("mimetype", "x"), ("styles.xml", "<styles/>"));

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes, extension));
    }

    [Fact]
    public void ExtractText_DocxPackageNamedOdt_GivesEmpty()
    {
        // Wrong format for the extension: the ODF part isn't there
        var bytes = OfficeDocs.Docx("<w:p><w:r><w:t>Word</w:t></w:r></w:p>");

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    [Fact]
    public void ExtractText_MalformedXml_GivesEmpty()
    {
        var bytes = OfficeDocs.Zip(("content.xml", "<office:document-content><text:p>unclosed"));

        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(bytes, ".odt"));
    }

    [Fact]
    public void ExtractText_ExternalEntity_IsNeverResolved()
    {
        var secretFile = Path.Combine(Path.GetTempPath(), $"alfred-xxe-{Guid.NewGuid():N}.txt");
        const string secret = "TOP-SECRET-XXE-MARKER";
        File.WriteAllText(secretFile, secret);
        try
        {
            var uri = new Uri(secretFile).AbsoluteUri;
            var bytes = OfficeDocs.Zip(("content.xml",
                $"<?xml version=\"1.0\"?><!DOCTYPE doc [<!ENTITY xxe SYSTEM \"{uri}\">]>" +
                $"<office:document-content {OfficeDocs.OdfNamespaces}><office:body><office:text><text:p>Leak: &xxe;</text:p></office:text></office:body></office:document-content>"));

            var text = OfficeDocumentTextExtractor.ExtractText(bytes, ".odt");

            Assert.DoesNotContain(secret, text);
            Assert.Equal(string.Empty, text); // DTDs are refused outright
        }
        finally
        {
            File.Delete(secretFile);
        }
    }

    [Fact]
    public void ExtractText_InternalEntityExpansion_IsRefused()
    {
        // Billion-laughs shape: any DTD is refused, so nothing expands
        var bytes = OfficeDocs.Docx("<w:p><w:r><w:t>ok</w:t></w:r></w:p>");
        var withDtd = OfficeDocs.Zip(("word/document.xml",
            "<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY a \"lol\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;\">]>" +
            $"<w:document xmlns:w=\"{OfficeDocs.WordNs}\"><w:body><w:p><w:r><w:t>&b;</w:t></w:r></w:p></w:body></w:document>"));

        Assert.Equal("ok", OfficeDocumentTextExtractor.ExtractText(bytes, ".docx"));
        Assert.Equal(string.Empty, OfficeDocumentTextExtractor.ExtractText(withDtd, ".docx"));
    }
}
