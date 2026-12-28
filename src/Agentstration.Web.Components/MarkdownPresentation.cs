using System.Globalization;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agentstration.Web.Components;

internal static class MarkdownPresentation
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables()
        .Build();

    public static string? Format(string source)
    {
        // Keep oversized output readable in source mode without building a large document tree.
        if (source.Length > 256 * 1024) return null;
        var document = Markdown.Parse(source, Pipeline);
        var firstLevel = document.Descendants<HeadingBlock>().Select(h => h.Level).DefaultIfEmpty(1).Min();
        foreach (var heading in document.Descendants<HeadingBlock>())
            heading.Level = Math.Min(6, 3 + heading.Level - firstLevel);

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.Insert(0, new LinkRenderer());
        renderer.ObjectRenderers.Insert(0, new AutoLinkRenderer());
        renderer.Render(document);
        return writer.ToString();
    }

    private static bool OpenLink(HtmlRenderer renderer, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return false;

        renderer.Write("<a href=\"");
        renderer.WriteEscapeUrl(uri.AbsoluteUri);
        renderer.Write("\" target=\"_blank\" rel=\"noopener noreferrer\">");
        return true;
    }

    private sealed class LinkRenderer : HtmlObjectRenderer<LinkInline>
    {
        protected override void Write(HtmlRenderer renderer, LinkInline obj)
        {
            // Keep image descriptions as text. Displaying an answer must not contact remote servers.
            var linked = !obj.IsImage && OpenLink(renderer, obj.Url);
            renderer.WriteChildren(obj);
            if (linked) renderer.Write("</a>");
        }
    }

    private sealed class AutoLinkRenderer : HtmlObjectRenderer<AutolinkInline>
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline obj)
        {
            var linked = OpenLink(renderer, obj.Url);
            renderer.WriteEscape(obj.Url);
            if (linked) renderer.Write("</a>");
        }
    }
}
