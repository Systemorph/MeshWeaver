using System.ComponentModel;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.ContentCollections;

/// <summary>
/// Layout area that renders content-collection files (markdown, images, documents, and other
/// text formats) into UI controls, resolving the collection and path from the area's reference.
/// </summary>
public static class ContentLayoutArea
{
    private static UiControl RenderContent(string path, object content, bool isPresentationMode = false)
    {
        return Template.Bind(content, a => GetControl(path, content, isPresentationMode));
    }

    private static UiControl GetControl(string path, object content, bool isPresentationMode = false)
    {
        if (content is MarkdownElement md)
            // A content-collection markdown page is authored content — a notebook — so its cells run
            // (MarkdownControl.ExecutesCode). Converted documents and plain text below stay inert.
            return new MarkdownControl(md.Content)
            {
                Html = md.PrerenderedHtml, CodeSubmissions = md.CodeSubmissions, ExecutesCode = true
            };
        if (content is string str)
        {
            return Path.GetExtension(path) switch
            {
                ".html" => new HtmlControl(str),
                ".xml" => new MarkdownControl($"```xml\n{str}\n```"),
                ".json" => new MarkdownControl($"```json\n{str}\n```"),
                ".cs" => new MarkdownControl($"```csharp\n{str}\n```"),
                ".js" => new MarkdownControl($"```javascript\n{str}\n```"),
                ".ts" => new MarkdownControl($"```typescript\n{str}\n```"),
                ".css" => new MarkdownControl($"```css\n{str}\n```"),
                ".yaml" => new MarkdownControl($"```yaml\n{str}\n```"),
                ".sql" => new MarkdownControl($"```sql\n{str}\n```"),
                ".py" => new MarkdownControl($"```python\n{str}\n```"),
                ".r" => new MarkdownControl($"```r\n{str}\n```"),
                _ => new MarkdownControl(str)
            };
        }

        return new MarkdownControl($"Unknown content type {content.GetType().Name}");
    }

    /// <summary>
    /// The genuine IO leaves (collection load, file streams, document transforms) bridge
    /// through the FileSystem <see cref="IIoPool"/>; the layout area itself is fully
    /// reactive — no async, no Task surface (Doc/Architecture/AsynchronousCalls.md,
    /// ControlledIoPooling.md).
    /// </summary>
    internal static IIoPool GetIoPool(IMessageHub hub)
        => hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
           ?? IoPool.Unbounded;

    /// <summary>
    /// Renders file content based on mime type.
    /// Handles unified content reference format where the path is passed via $Content area.
    /// Format: collection/path or collection@partition/path
    /// </summary>
    [Browsable(false)]
    public static IObservable<UiControl?> Content(LayoutAreaHost host, RenderingContext _)
    {
        var idString = host.Reference.Id?.ToString() ?? "";

        // Format: collection/path or collection@partition/path
        return HandleContentReference(host, idString);
    }

    private static IObservable<UiControl?> HandleContentReference(
        LayoutAreaHost host,
        string idString)
    {
        // First split by ? to separate path from query parameters, then split path by /
        var pathPart = idString.Split('?')[0];
        var split = pathPart.Split('/');

        if (split is null || split.Length < 2)
            return Observable.Return<UiControl?>(new MarkdownControl("Path must be specified in the form of /collection/article"));

        // Parse query parameters from LayoutAreaReference
        var isPresentationMode = host.Reference.HasParameter("presentation") &&
                                 host.Reference.GetParameterValue("presentation")?.ToLower() == "true";

        var articleService = host.Hub.GetContentService();
        return articleService.GetCollection(split[0])
            .SelectMany(collection =>
            {
                if (collection is null)
                    return Observable.Return<UiControl?>(new MarkdownControl($"Collection {split[0]} not found."));
                var path = string.Join('/', split.Skip(1));

                var contentStream = collection.GetMarkdown(path);
                if (contentStream is null)
                    return Observable.Return<UiControl?>(new MarkdownControl($"{path} not found in collection {collection}."));

                return contentStream.Select(a => (UiControl?)(a is null
                    ? new MarkdownControl($"{path} not found in collection {collection}")
                    : RenderContent(path, a, isPresentationMode)));
            });
    }

    private static bool IsImageFile(string extension) => extension switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico" or ".bmp" => true,
        ".svg" => true,
        _ => false
    };

    private static bool IsDocumentFile(string extension) => extension is ".docx";

    /// <summary>
    /// A Word document as readable text, under a link to the ORIGINAL file: the text is a conversion,
    /// so the page always offers the document itself too.
    /// </summary>
    private static IObservable<UiControl?> RenderDocumentContent(
        LayoutAreaHost host,
        ContentCollection collection,
        string collectionName,
        string filePath)
    {
        var hub = host.Hub;
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var transformer = hub.ServiceProvider.GetServices<IContentTransformer>()
            .FirstOrDefault(t => t.SupportedExtensions.Contains(ext));

        if (transformer == null)
            return Observable.Return<UiControl?>(RenderDownloadCard(host, collectionName, filePath));

        // The file read + document→markdown transform run inside the collection's pooled leaf.
        return collection.GetContentAsText(filePath, [transformer])
            .Select(markdown => (UiControl?)(markdown is null
                ? new MarkdownControl($"Document not found: {filePath}")
                : Controls.Stack
                    .WithWidth("100%")
                    .WithVerticalGap(8)
                    .WithView(DownloadOriginal(host, collectionName, filePath))
                    .WithView(new MarkdownControl(markdown))))
            .Catch((Exception ex) => Observable.Return<UiControl?>(
                new MarkdownControl($"Error converting document {filePath}: {ex.Message}")));
    }

    /// <summary>The tallest a content picture is drawn: it fits the viewport below the page chrome.</summary>
    public const string ContentImageMaxHeight = "80vh";

    /// <summary>The control a content picture is drawn with: bounded to the column's width and the viewport's height. Pure.</summary>
    public static ImageControl ContentImage(object source, string fileName)
        => Controls.Image(source, fileName).WithMaxWidth("100%").WithMaxHeight(ContentImageMaxHeight);

    private static IObservable<UiControl?> RenderImageContent(
        IIoPool ioPool,
        ContentCollection collection,
        string filePath,
        string extension)
    {
        // The full file read happens inside the collection's pooled leaf; only the (CPU-cheap)
        // base64/text conversion runs on the emission.
        return collection.GetContentBytes(filePath)
            .Select(bytes =>
            {
                if (bytes is null)
                    return (UiControl?)new MarkdownControl($"Image not found: {filePath}");

                // A platform image, bounded to the content column with its natural aspect. Every
                // format — SVG included — travels as a data URI and is drawn as an <img>, so markup in
                // an uploaded file runs no script, and a content picture is never put on the icon
                // backplate that an inline-svg ICON gets.
                // An SVG image is parsed as a standalone XML document, which renders NOTHING without
                // the namespace declarations inline HTML tolerated — AsSvgDocument adds the ones the
                // author left out (the SVG namespace, the xlink prefix when it is used).
                var payload = extension == ".svg"
                    ? System.Text.Encoding.UTF8.GetBytes(ImageSources.AsSvgDocument(System.Text.Encoding.UTF8.GetString(bytes)))
                    : bytes;
                // 🚨 Bounded in height too (ContentImage): a phone screenshot at panel width is several
                // screens tall, and the reader had to scroll to see it (MeshWeaver.Plugins#7190).
                return ContentImage(new Icon(Icon.UrlProvider, $"data:{GetMimeType(extension)};base64,{Convert.ToBase64String(payload)}"),
                    Path.GetFileName(filePath));
            })
            .Catch((Exception ex) => Observable.Return<UiControl?>(
                new MarkdownControl($"Error loading image {filePath}: {ex.Message}")));
    }

    private static string GetMimeType(string extension) => extension switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".ico" => "image/x-icon",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// Renders the MeshNode's own content from the Content property.
    /// Used when $Content area is accessed without a path.
    ///
    /// <para>A TEMPLATE (Doc/GUI/DataBinding → "Templates first, data later"): the
    /// <see cref="MarkdownControl"/> is returned at once, bound to a projection of the node's
    /// markdown, and follows every later edit. It used to be built only once the node had been
    /// read, out of the text of that moment.</para>
    /// </summary>
    private static IObservable<UiControl?> RenderNodeContent(LayoutAreaHost host)
        => Observable.Return<UiControl?>(
            NodeMarkdown(host.Workspace, host.Hub.Address.ToString()).BoundMarkdown(NodeContentDataId));

    /// <summary>The data id the node's own markdown is projected under.</summary>
    internal const string NodeContentDataId = "nodeContent";

    /// <summary>The live markdown of the hub's own node, or a one-line notice when there is none.</summary>
    private static IObservable<string> NodeMarkdown(IWorkspace workspace, string hubPath)
        => (workspace.GetStream<MeshNode>()?.Select(nodes => nodes ?? Array.Empty<MeshNode>())
                ?? Observable.Return<MeshNode[]>(Array.Empty<MeshNode>()))
            .Select(nodes => nodes.FirstOrDefault(n => n.Path == hubPath) is not { } node
                ? $"*Node not found: {hubPath}*"
                : GetMarkdownContent(node) is { } content && !string.IsNullOrWhiteSpace(content)
                    ? content
                    : "*No content available.*");

    /// <summary>
    /// Extracts markdown content from a MeshNode's Content property.
    /// Handles MarkdownDocument JSON format with $type and content fields.
    /// </summary>
    private static string GetMarkdownContent(MeshNode node)
    {
        if (node.Content == null)
            return string.Empty;

        // Handle MarkdownContent (from MarkdownFileParser)
        if (node.Content is MarkdownContent markdownContent)
            return markdownContent.Content;

        // Handle MarkdownDocument content (JSON with $type and content fields)
        if (node.Content is JsonElement jsonElement)
        {
            if (jsonElement.TryGetProperty("$type", out var typeProperty))
            {
                var typeName = typeProperty.GetString();
                if (typeName == "MarkdownDocument" && jsonElement.TryGetProperty("content", out var contentProperty))
                {
                    return contentProperty.GetString() ?? string.Empty;
                }
            }

            // Try to get content directly if it's just a string JSON value
            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                return jsonElement.GetString() ?? string.Empty;
            }
        }

        // Handle string content directly
        if (node.Content is string strContent)
            return strContent;

        return string.Empty;
    }

    /// <summary>
    /// Handles unified content references ($Content area).
    /// The host.Reference.Id contains the path like "Markdown/images/meshbros.png"
    /// Format:
    ///   - (empty) - renders the MeshNode's own content from the Content property
    ///   - path (uses default collection)
    ///   - collection/path
    ///   - collection@partition/path
    /// </summary>
    [Browsable(false)]
    public static IObservable<UiControl?> UnifiedContent(LayoutAreaHost host, RenderingContext _)
        // Defer so a synchronously-throwing prologue surfaces through the same
        // rendered-error path the old try/catch produced.
        => Observable.Defer(() => UnifiedContentCore(host))
            .Catch((Exception ex) => Observable.Return<UiControl?>(
                new MarkdownControl($"Error loading content: {ex.Message}")));

    /// <summary>
    /// A content reference id may carry a query string (an embed appends <c>?showHeader=false</c>);
    /// the query is a parameter, never part of the collection path.
    /// </summary>
    public static string StripQuery(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return "";
        var q = id.IndexOf('?');
        return q < 0 ? id : id[..q];
    }

    private static IObservable<UiControl?> UnifiedContentCore(LayoutAreaHost host)
    {
        var contentPath = StripQuery(host.Reference.Id?.ToString());

        // If no path specified, render the node's own content from the MeshNode.Content property
        if (string.IsNullOrEmpty(contentPath))
        {
            return RenderNodeContent(host);
        }

        // Split collection from file path
        // If no slash, use the default collection name
        var firstSlash = contentPath.IndexOf('/');
        string collectionPart;
        string filePath;

        if (firstSlash < 0)
        {
            // No slash - use default collection
            collectionPart = ContentCollectionsExtensions.DefaultCollectionName;
            filePath = contentPath;
        }
        else
        {
            collectionPart = contentPath[..firstSlash];
            filePath = contentPath[(firstSlash + 1)..];
        }

        // The URL id is percent-encoded by the browser; decode each segment of the file path
        // before it is matched against the collection's stored item names (RenderFile re-encodes
        // it with Uri.EscapeDataString when building the static URL — this is its inverse).
        filePath = ContentCollectionsExtensions.DecodeCollectionPath(filePath);

        if (string.IsNullOrEmpty(filePath))
            return Observable.Return<UiControl?>(new MarkdownControl($"Empty file path in: {contentPath}"));

        // Get the collection (collectionPart may include @partition)
        var articleService = host.Hub.GetContentService();
        return articleService.GetCollection(collectionPart)
            .SelectMany(collection =>
            {
                if (collection is null)
                    return Observable.Return<UiControl?>(new MarkdownControl($"Collection '{collectionPart}' not found. Ensure the collection is mapped using MapContentCollection."));

                return RenderFile(host, collection, collectionPart, filePath);
            });
    }

    /// <summary>
    /// Renders a single file from <paramref name="collection"/> by extension: images inline,
    /// binary documents via <see cref="IContentTransformer"/>, PDFs embedded from the static
    /// endpoint, everything else through the markdown pipeline. Shared by the unified
    /// <c>$Content</c> area and the collection-named area (<see cref="CollectionNamedLayoutArea"/>).
    /// </summary>
    internal static IObservable<UiControl?> RenderFile(
        LayoutAreaHost host, ContentCollection collection, string collectionName, string filePath)
        // Every file carries the actions packages declare for its kind (an image editor's "Edit
        // picture", a PDF signer), above the file; a file without any shows alone.
        => WithFileActions(host, collectionName, filePath, RenderFileView(host, collection, collectionName, filePath));

    private static IObservable<UiControl?> RenderFileView(
        LayoutAreaHost host, ContentCollection collection, string collectionName, string filePath)
    {
        var ioPool = GetIoPool(host.Hub);
        var extension = Path.GetExtension(filePath).ToLowerInvariant();

        // For images, get the raw content and render appropriately
        if (IsImageFile(extension))
            return RenderImageContent(ioPool, collection, filePath, extension);

        // For binary document formats, convert to markdown via IContentTransformer
        if (IsDocumentFile(extension))
            return RenderDocumentContent(host, collection, collectionName, filePath);

        // PDFs render embedded from the static endpoint (the markdown pipeline would read binary).
        if (extension == ".pdf")
            return Observable.Return<UiControl?>(RenderPdf(host, collectionName, filePath));

        // Excel, PowerPoint, archives, media: no viewer here and no text form, so the page says so and
        // offers the original (the markdown pipeline would read the bytes as text).
        if (BinaryContentSniffer.KnownBinaryTypes.ContainsKey(extension))
            return Observable.Return<UiControl?>(RenderDownloadCard(host, collectionName, filePath));

        // For other content types, use the existing GetMarkdown pipeline
        var contentStream = collection.GetMarkdown(filePath);
        if (contentStream is null)
            return Observable.Return<UiControl?>(new MarkdownControl($"File '{filePath}' not found in collection '{collectionName}'."));

        return contentStream.Select(content => (UiControl?)(content is null
            ? new MarkdownControl($"File '{filePath}' not found in collection '{collectionName}'")
            : RenderContent(filePath, content, false)));
    }

    /// <summary>
    /// <paramref name="view"/> under the row of <see cref="FileAction"/>s the viewer may use on the
    /// file (<see cref="IFileActionSource"/>), live: an action that appears or goes (a package
    /// acquired, a grant revoked) redraws the row. With no source registered, or no action, the view
    /// is returned as it is.
    /// </summary>
    internal static IObservable<UiControl?> WithFileActions(
        LayoutAreaHost host, string collectionName, string filePath, IObservable<UiControl?> view)
    {
        if (host.Hub.ServiceProvider.GetService<IFileActionSource>() is not { } source)
            return view;
        var actions = source.For(host, host.Hub.Address.ToString(), collectionName, filePath)
            .StartWithInline((IReadOnlyList<FileAction>)[]);
        return view.CombineLatest(actions, (content, list) => FileActionControls.Row(list) is { } row
            ? (UiControl?)Controls.Stack.WithWidth("100%").WithVerticalGap(8).WithView(row).WithView(content)
            : content);
    }

    /// <summary>The PDF reader's frame height: viewport-relative, so it fits any screen.</summary>
    internal const string PdfFrameHeight = "85vh";

    /// <summary>The access-controlled address of the original file; each path segment is URL-encoded.</summary>
    private static string OriginalUrl(LayoutAreaHost host, string collectionName, string filePath)
        => ContentCollectionsExtensions.GetContentFileUrl(
            host.Hub.Address.ToString()!, collectionName,
            string.Join('/', filePath.Split('/').Select(Uri.EscapeDataString)));

    private static LinkControl DownloadOriginal(LayoutAreaHost host, string collectionName, string filePath)
        => Controls.Link(host.Localize("files.downloadOriginal"), OriginalUrl(host, collectionName, filePath) + "?download")
            .WithDownload(Path.GetFileName(filePath));

    /// <summary>A file the page cannot show: its name, a sentence that says so, and the original as a download.</summary>
    private static UiControl RenderDownloadCard(LayoutAreaHost host, string collectionName, string filePath)
        => Controls.Stack
            .WithVerticalGap(8)
            .WithView(Controls.Label(Path.GetFileName(filePath)).WithWeight(FontWeight.Bold))
            .WithView(Controls.Label(host.Localize("files.noPreview")))
            .WithView(DownloadOriginal(host, collectionName, filePath))
            .AddSkin(Skins.Card);

    private static UiControl RenderPdf(LayoutAreaHost host, string collectionName, string filePath)
    {
        // The file name/path is USER content (uploads): URL-encode each path segment so a crafted
        // name cannot alter the address. The frame and the link are platform controls, which encode
        // every value they draw.
        // Access-controlled content route — NEVER /static (issue #587): a PDF in a private Space
        // must not be readable by URL alone.
        var contentUrl = OriginalUrl(host, collectionName, filePath);
        var fileName = Path.GetFileName(filePath);
        return Controls.Stack
            .WithWidth("100%")
            .WithVerticalGap(8)
            // The reader fills the viewport (the 600px frame default is half a tall screen): 85vh leaves room for
            // the page header and the download link beneath it.
            .WithView(Controls.Embed(contentUrl, fileName).WithHeight(PdfFrameHeight))
            .WithView(Controls.Link(host.Localize("content.downloadPdf"), contentUrl + "?download").WithDownload(fileName));
    }
}
