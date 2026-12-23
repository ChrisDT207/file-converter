using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using D = DocumentFormat.OpenXml.Drawing;

namespace FileConverter.Infrastructure.Documents;

public static class PptxWriter
{
    private const double EmuPerDip = 9525;

    /// <summary>A presentation with one full-slide PNG per slide.</summary>
    public static void WritePictureDeck(IReadOnlyList<byte[]> slides, double widthDip, double heightDip, string path)
    {
        // PowerPoint accepts slides between 1 and 56 inches.
        var fit = Math.Min(1, 5000 / Math.Max(widthDip, heightDip));
        int cx = (int)Math.Max(914400, widthDip * fit * EmuPerDip), cy = (int)Math.Max(914400, heightDip * fit * EmuPerDip);

        using var deck = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var main = deck.AddPresentationPart();
        var master = main.AddNewPart<SlideMasterPart>("rId1");
        var layout = master.AddNewPart<SlideLayoutPart>("rId1");
        master.AddNewPart<ThemePart>("rId2").Theme = CreateTheme();
        layout.AddPart(master, "rId1");

        layout.SlideLayout = new SlideLayout(new CommonSlideData(EmptyTree()), new ColorMapOverride(new D.MasterColorMapping())) { Type = SlideLayoutValues.Blank };
        master.SlideMaster = new SlideMaster(
            new CommonSlideData(EmptyTree()),
            new ColorMap
            {
                Background1 = D.ColorSchemeIndexValues.Light1, Text1 = D.ColorSchemeIndexValues.Dark1,
                Background2 = D.ColorSchemeIndexValues.Light2, Text2 = D.ColorSchemeIndexValues.Dark2,
                Accent1 = D.ColorSchemeIndexValues.Accent1, Accent2 = D.ColorSchemeIndexValues.Accent2, Accent3 = D.ColorSchemeIndexValues.Accent3,
                Accent4 = D.ColorSchemeIndexValues.Accent4, Accent5 = D.ColorSchemeIndexValues.Accent5, Accent6 = D.ColorSchemeIndexValues.Accent6,
                Hyperlink = D.ColorSchemeIndexValues.Hyperlink, FollowedHyperlink = D.ColorSchemeIndexValues.FollowedHyperlink
            },
            new SlideLayoutIdList(new SlideLayoutId { Id = 2147483649U, RelationshipId = "rId1" }));

        var ids = new SlideIdList();
        for (int i = 0; i < slides.Count; i++)
        {
            var part = main.AddNewPart<SlidePart>($"rId{i + 10}");
            part.AddPart(layout, "rId1");
            var image = part.AddImagePart(ImagePartType.Png, "rId2");
            using (var ms = new MemoryStream(slides[i])) image.FeedData(ms);

            var tree = EmptyTree();
            tree.Append(new Picture(
                new NonVisualPictureProperties(
                    new NonVisualDrawingProperties { Id = 2, Name = $"Page {i + 1}" },
                    new NonVisualPictureDrawingProperties(new D.PictureLocks { NoChangeAspect = true }),
                    new ApplicationNonVisualDrawingProperties()),
                new BlipFill(new D.Blip { Embed = "rId2" }, new D.Stretch(new D.FillRectangle())),
                new ShapeProperties(
                    new D.Transform2D(new D.Offset { X = 0, Y = 0 }, new D.Extents { Cx = cx, Cy = cy }),
                    new D.PresetGeometry(new D.AdjustValueList()) { Preset = D.ShapeTypeValues.Rectangle })));
            part.Slide = new Slide(new CommonSlideData(tree), new ColorMapOverride(new D.MasterColorMapping()));
            ids.Append(new SlideId { Id = (uint)(256 + i), RelationshipId = $"rId{i + 10}" });
        }

        main.Presentation = new Presentation(
            new SlideMasterIdList(new SlideMasterId { Id = 2147483648U, RelationshipId = "rId1" }),
            ids,
            new SlideSize { Cx = cx, Cy = cy },
            new NotesSize { Cx = 6858000, Cy = 9144000 });
    }

    private static ShapeTree EmptyTree() => new(
        new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 1, Name = "" }, new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
        new GroupShapeProperties(new D.TransformGroup()));

    private static D.Theme CreateTheme()
    {
        static T Color<T>(string rgb) where T : D.Color2Type, new() => new() { RgbColorModelHex = new D.RgbColorModelHex { Val = rgb } };
        static D.SolidFill Fill() => new(new D.SchemeColor { Val = D.SchemeColorValues.PhColor });
        static D.Outline Line() => new(Fill()) { Width = 9525 };
        static D.EffectStyle Effect() => new(new D.EffectList());
        static OpenXmlElement[] Fonts() => new OpenXmlElement[] { new D.LatinFont { Typeface = "Calibri" }, new D.EastAsianFont { Typeface = "" }, new D.ComplexScriptFont { Typeface = "" } };

        return new D.Theme(new D.ThemeElements(
            new D.ColorScheme(
                Color<D.Dark1Color>("000000"), Color<D.Light1Color>("FFFFFF"), Color<D.Dark2Color>("44546A"), Color<D.Light2Color>("E7E6E6"),
                Color<D.Accent1Color>("4472C4"), Color<D.Accent2Color>("ED7D31"), Color<D.Accent3Color>("A5A5A5"),
                Color<D.Accent4Color>("FFC000"), Color<D.Accent5Color>("5B9BD5"), Color<D.Accent6Color>("70AD47"),
                Color<D.Hyperlink>("0563C1"), Color<D.FollowedHyperlinkColor>("954F72")) { Name = "Office" },
            new D.FontScheme(new D.MajorFont(Fonts()), new D.MinorFont(Fonts())) { Name = "Office" },
            new D.FormatScheme(
                new D.FillStyleList(Fill(), Fill(), Fill()), new D.LineStyleList(Line(), Line(), Line()),
                new D.EffectStyleList(Effect(), Effect(), Effect()), new D.BackgroundFillStyleList(Fill(), Fill(), Fill())) { Name = "Office" }))
        { Name = "Office" };
    }
}
