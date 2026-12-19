using System.Reactive.Linq;
using System.Text.Json;
using Markdig;
using Markdig.Syntax;
using MeshWeaver.Data;
using MeshWeaver.Kernel;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Markdown;

/// <summary>
/// Pure helpers that back the Blazor MarkdownView / CollaborativeMarkdownView components.
/// No Blazor, no DI, no async — every method is directly unit-testable.
///
/// Two distinct concerns live here:
///
/// 1. Coercion of layout-stream values. MarkdownControl declares Markdown/Html/CodeSubmissions
///    as <c>object</c>, so when a control round-trips through the layout stream the values
///    arrive on the client as <see cref="JsonElement"/>. These coerce helpers unbox them back
///    to the typed values the view needs.
///
/// 2. Markdig pipeline orchestration. Parsing markdown, extracting executable code blocks,
///    rendering to HTML, and substituting the kernel-address placeholder. Identical between
///    the simple and collaborative views.
/// </summary>
public static class MarkdownViewLogic
{
    /// <summary>
    /// Unboxes a layout-stream value to a string, handling the <see cref="JsonElement"/> round-trip
    /// (string elements decode to their value; null elements to null; other kinds to raw JSON text).
    /// </summary>
    /// <param name="value">The boxed value from the layout stream.</param>
    /// <returns>The coerced string, or null.</returns>
    public static string? CoerceString(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null } => null,
        JsonElement e => e.GetRawText(),
        _ => value.ToString()
    };

    /// <summary>
    /// Unboxes a layout-stream value to a bool, handling the <see cref="JsonElement"/> round-trip
    /// (true/false elements) and falling back to <paramref name="defaultValue"/> for anything else.
    /// </summary>
    /// <param name="value">The boxed value from the layout stream.</param>
    /// <param name="defaultValue">The value returned when <paramref name="value"/> is null or not a recognised bool.</param>
    /// <returns>The coerced boolean.</returns>
    public static bool CoerceBool(object? value, bool defaultValue = false) => value switch
    {
        null => defaultValue,
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        _ => defaultValue
    };

    /// <summary>
    /// Returns a typed list of submissions from any wire form:
    /// already-typed list, JsonElement array (the layout-stream round-trip case),
    /// or null for everything else. Malformed JSON returns null rather than throwing —
    /// the caller handles the "no submissions" state gracefully.
    /// </summary>
    public static IReadOnlyList<SubmitCodeRequest>? CoerceCodeSubmissions(
        object? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case null: return null;
            case IReadOnlyList<SubmitCodeRequest> typed: return typed;
            case IEnumerable<SubmitCodeRequest> typed: return typed.ToList();
            case JsonElement { ValueKind: JsonValueKind.Array } array:
                try
                {
                    return JsonSerializer.Deserialize<IReadOnlyList<SubmitCodeRequest>>(
                        array.GetRawText(), options);
                }
                catch (JsonException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// Full parse + render pipeline used by the Blazor views.
    /// Applies the annotation transform (for collaborative views) before Markdig,
    /// extracts every <see cref="ExecutableCodeBlock"/>, and returns rendered HTML
    /// with the kernel-address placeholder still embedded — call
    /// <see cref="ReplaceKernelPlaceholder"/> once the kernel address is known.
    /// </summary>
    public static MarkdownRenderResult Render(
        string markdown,
        object? collection,
        string? currentNodePath)
        => RenderWith(markdown,
            MarkdownExtensions.CreateMarkdownPipeline(collection, currentNodePath), executesCode: true);

    /// <summary>
    /// <see cref="Render"/> for markdown whose producer did NOT opt its fences in
    /// (<c>MarkdownControl.ExecutesCode</c> false): the result carries NO submissions and NO kernel
    /// placeholder — every <c>--execute</c> / <c>--render</c> fence is an ordinary code block, so a
    /// view has nothing to submit, whatever the text says and whenever it arrives. A separate name
    /// rather than an overload, so existing <c>cref</c>s to <see cref="Render"/> stay unambiguous.
    /// </summary>
    /// <param name="markdown">The markdown to render.</param>
    /// <param name="collection">The content collection used for image hrefs, or null.</param>
    /// <param name="currentNodePath">The node path relative references resolve against, or null.</param>
    /// <returns>The rendered HTML; never any submission.</returns>
    public static MarkdownRenderResult RenderInert(
        string markdown,
        object? collection,
        string? currentNodePath)
        => RenderWith(markdown,
            MarkdownExtensions.CreateInertMarkdownPipeline(collection, currentNodePath), executesCode: false);

    private static MarkdownRenderResult RenderWith(
        string markdown,
        MarkdownPipeline pipeline,
        bool executesCode)
    {
        if (string.IsNullOrEmpty(markdown))
            return new MarkdownRenderResult(string.Empty, null);

        var transformed = AnnotationMarkdownExtension.TransformAnnotations(markdown);
        var document = Markdig.Markdown.Parse(transformed, pipeline);

        var submissions = executesCode ? ExtractSubmissions(document) : null;
        var html = document.ToHtml(pipeline);

        return new MarkdownRenderResult(html, submissions);
    }

    /// <summary>
    /// The rendering a view shows for a <c>MarkdownControl</c>, honouring its
    /// <c>ExecutesCode</c> decision — the one place a client decides whether there is anything to
    /// submit to a kernel. Pure.
    /// <list type="bullet">
    ///   <item><b>Executing</b>: the producer's pre-rendered <paramref name="html"/> and
    ///   <paramref name="providedSubmissions"/> win; otherwise the markdown is rendered (or, for
    ///   pre-rendered HTML that kept the kernel placeholder, its submissions re-extracted).</item>
    ///   <item><b>Not executing</b>: no submission ever, whatever the producer supplied. The markdown
    ///   is rendered inert; pre-rendered HTML is used only when it carries no kernel placeholder —
    ///   one that does is re-rendered from the markdown, or, with no markdown to render, has its
    ///   result areas replaced by the static "unavailable" notice (never a live address) and its
    ///   cell frame, Run toolbar and editor markers stripped, so the code reads as ordinary code.</item>
    /// </list>
    /// </summary>
    /// <param name="markdown">The control's markdown, or null.</param>
    /// <param name="html">The control's pre-rendered HTML, or null.</param>
    /// <param name="providedSubmissions">Submissions the producer attached, or null.</param>
    /// <param name="executesCode">The control's <c>ExecutesCode</c>.</param>
    /// <param name="collection">The content collection used for image hrefs, or null.</param>
    /// <param name="currentNodePath">The node path relative references resolve against, or null.</param>
    /// <param name="locale">The viewer's language for the static notice; null is English.</param>
    /// <returns>The HTML to show and the submissions a view may run (null when none).</returns>
    public static MarkdownRenderResult ResolveRendering(
        string? markdown,
        string? html,
        IReadOnlyList<SubmitCodeRequest>? providedSubmissions,
        bool executesCode,
        object? collection,
        string? currentNodePath,
        string? locale = null)
    {
        var hasKernelPlaceholder = html is not null
                                   && html.Contains(ExecutableCodeBlockRenderer.KernelAddressPlaceholder);
        if (executesCode)
        {
            if (html is null)
            {
                if (string.IsNullOrEmpty(markdown))
                    return new MarkdownRenderResult(string.Empty, providedSubmissions);
                var rendered = Render(markdown, collection, currentNodePath);
                return new MarkdownRenderResult(rendered.Html, providedSubmissions ?? rendered.CodeSubmissions);
            }
            var submissions = providedSubmissions
                              ?? (hasKernelPlaceholder && !string.IsNullOrEmpty(markdown)
                                  ? ExtractCodeSubmissions(markdown, collection, currentNodePath)
                                  : null);
            return new MarkdownRenderResult(html, submissions);
        }

        if (html is not null && !hasKernelPlaceholder)
            return new MarkdownRenderResult(html, null);
        if (!string.IsNullOrEmpty(markdown))
            return RenderInert(markdown, collection, currentNodePath);
        return new MarkdownRenderResult(
            html is null ? string.Empty : StripExecutableCellMarkup(DisableKernelPlaceholder(html, locale)), null);
    }

    /// <summary>
    /// Turns the notebook-cell markup <see cref="ExecutableCodeBlockRenderer"/> writes for an
    /// executable fence into ordinary markup: the Run toolbar marker is dropped, the code segment
    /// loses the submission id / language attributes a client hydrates into an editor, and the cell
    /// and output frames lose the classes a client keys off. The code itself stays visible. Only the
    /// renderer's own exact emissions match — authored text inside a fence is HTML-encoded, so it can
    /// never spell these tags.
    /// </summary>
    private static string StripExecutableCellMarkup(string html)
    {
        var toolbar = $"<div class=\"{ExecutableCodeBlockRenderer.CellToolbarClass}\" "
                      + $"{ExecutableCodeBlockRenderer.SubmissionIdAttribute}=\"[^\"]*\" "
                      + $"{ExecutableCodeBlockRenderer.LanguageAttribute}=\"[^\"]*\"></div>";
        var codeSegment = $"<div class=\"{ExecutableCodeBlockRenderer.CellCodeClass}\" "
                          + $"{ExecutableCodeBlockRenderer.SubmissionIdAttribute}=\"[^\"]*\" "
                          + $"{ExecutableCodeBlockRenderer.LanguageAttribute}=\"[^\"]*\">";
        html = System.Text.RegularExpressions.Regex.Replace(html, toolbar, string.Empty);
        html = System.Text.RegularExpressions.Regex.Replace(
            html, codeSegment, $"<div class=\"{ExecutableCodeBlockRenderer.CellCodeClass}\">");
        return html
            .Replace($"<div class=\"{ExecutableCodeBlockRenderer.CellOutputClass}\">", "<div>")
            .Replace($"<div class=\"{ExecutableCodeBlockRenderer.CellClass}\">", "<div>");
    }

    /// <summary>
    /// Parses the markdown only to recover the <see cref="SubmitCodeRequest"/> list —
    /// used when the server pre-rendered HTML (so Html is already set) but the
    /// CodeSubmissions sidecar didn't survive the wire trip.
    /// </summary>
    public static IReadOnlyList<SubmitCodeRequest>? ExtractCodeSubmissions(
        string markdown,
        object? collection,
        string? currentNodePath)
    {
        if (string.IsNullOrEmpty(markdown))
            return null;

        var pipeline = MarkdownExtensions.CreateMarkdownPipeline(collection, currentNodePath);
        var document = Markdig.Markdown.Parse(markdown, pipeline);
        return ExtractSubmissions(document);
    }

    /// <summary>
    /// Extracts submissions from an already-parsed document. Use when the caller
    /// needs the <see cref="MarkdownDocument"/> for additional rendering (e.g. source-map
    /// rendering in CollaborativeMarkdownView) and we don't want to parse twice.
    /// </summary>
    public static IReadOnlyList<SubmitCodeRequest>? ExtractCodeSubmissions(MarkdownDocument document)
        => ExtractSubmissions(document);

    /// <summary>
    /// Substitutes the literal placeholder <c>__KERNEL_ADDRESS__</c> in the rendered HTML
    /// with the actual kernel address this view instance will post submissions to.
    /// </summary>
    public static string ReplaceKernelPlaceholder(string html, Address kernelAddress)
    {
        if (string.IsNullOrEmpty(html)) return html;
        if (!html.Contains(ExecutableCodeBlockRenderer.KernelAddressPlaceholder)) return html;
        return html.Replace(
            ExecutableCodeBlockRenderer.KernelAddressPlaceholder,
            kernelAddress.ToString());
    }

    /// <summary>
    /// Resolves the executable-code-block result-area placeholders for RENDER, gating the LIVE
    /// (subscribing) embed on the per-view Activity being created + routable. This is the single
    /// decision the Blazor views call at render time; it has three states:
    /// <list type="bullet">
    ///   <item><b>No owner</b> → <see cref="DisableKernelPlaceholder(string,string?)"/>: a static notice, never a
    ///   subscription (there is no per-node hub to host the kernel).</item>
    ///   <item><b>Owned but <paramref name="kernelReady"/> = false</b> → <see cref="PendingKernelPlaceholder(string,string?)"/>:
    ///   a static, NON-subscribing "starting" notice.</item>
    ///   <item><b>Owned and <paramref name="kernelReady"/> = true</b> → <see cref="ReplaceKernelPlaceholder"/>:
    ///   the live <c>data-address</c> the Blazor renderer turns into a LayoutAreaControl that
    ///   subscribes to the kernel area and renders results.</item>
    /// </list>
    ///
    /// <para>🚨 <b>Why the gate.</b> Each executable block renders a
    /// <c>&lt;div class='layout-area' data-address='__KERNEL_ADDRESS__' …&gt;</c>. Embedding the LIVE
    /// address mounts one <c>LayoutAreaView</c> per block, each subscribing — via
    /// <c>Workspace.GetRemoteStream&lt;JsonElement,LayoutAreaReference&gt;</c>, which BYPASSES the
    /// <c>MeshNodeStreamCache</c> storm-breaker — to <c>{owner}/_Activity/markdown-{id}</c>. If that
    /// embed happens at first render (as it used to), every subscriber races
    /// <see cref="CreateActivityAndSubmit"/> and hits the activity BEFORE it exists → a
    /// <c>[ROUTE] NotFound</c> burst (measured ~59× on <c>Doc/DataMesh/InteractiveMarkdown</c>: one
    /// subscriber per executable block, re-opened across the prerender→interactive transition). So the
    /// live area is embedded ONLY once the activity is routable — the view flips
    /// <paramref name="kernelReady"/> from <see cref="CreateActivityAndSubmit"/>'s <c>onReady</c>
    /// callback and re-renders. Until then the user SEES a non-subscribing placeholder.</para>
    ///
    /// <para>🌍 <b>The locale-less overload renders its two notices in English.</b> It is kept so
    /// already-compiled callers keep binding (adding a parameter to an existing method is a binary
    /// break, an overload is not), but every RENDER path should call
    /// <see cref="RenderKernelResultAreas(string,string,bool,Address,string)"/> with
    /// <c>ViewerLocale()</c>: these notices sit INSIDE the cell frame, which makes them
    /// platform-owned text under clause 1 of
    /// <see href="/Doc/Architecture/ChromeAndContentLanguage">Chrome and content language</see> —
    /// they follow the VIEWER, not the author.</para>
    /// </summary>
    public static string RenderKernelResultAreas(
        string? html, string? ownerPath, bool kernelReady, Address kernelAddress)
        => RenderKernelResultAreas(html, ownerPath, kernelReady, kernelAddress, locale: null);

    /// <summary>
    /// <see cref="RenderKernelResultAreas(string,string,bool,Address)"/> with the VIEWER's language,
    /// threaded down to whichever of the two static notices this render resolves to.
    ///
    /// <para><paramref name="locale"/> is the viewer's language tag read EXPLICITLY off their
    /// <c>AccessContext</c> (<c>accessService.ViewerLocale()</c>) — never an ambient
    /// <c>CultureInfo.CurrentUICulture</c>, which on Blazor Server is the container's culture and
    /// therefore shared by every simultaneous viewer. <c>null</c> falls back to English.</para>
    /// </summary>
    public static string RenderKernelResultAreas(
        string? html, string? ownerPath, bool kernelReady, Address kernelAddress, string? locale)
    {
        if (string.IsNullOrEmpty(html))
            return html ?? string.Empty;

        if (string.IsNullOrEmpty(ownerPath))
            return DisableKernelPlaceholder(html, locale);

        return kernelReady
            ? ReplaceKernelPlaceholder(html, kernelAddress)
            : PendingKernelPlaceholder(html, locale);
    }

    /// <summary>
    /// Neutralises the executable-code-block result areas when the view has NO owning node, so
    /// interactive code does NOT storm the router. Each executable block renders a
    /// <c>&lt;div class='layout-area' data-address='__KERNEL_ADDRESS__' …&gt;</c> that the Blazor
    /// renderer turns into a live LayoutAreaControl subscribing to the kernel address. Without an
    /// owner the only address we could embed is a bare <c>_Activity/markdown-{id}</c> — an
    /// ownerless path that NotFound-storms (the same defect <see cref="ActivityNodeGuard"/> blocks
    /// at create time). Instead we replace each kernel area div with a static, non-subscribing
    /// notice so the user SEES that execution is unavailable here, and the renderer never opens a
    /// subscription to a phantom address (an empty <c>data-address</c> is skipped by
    /// <c>MarkdownHtmlRenderer.RenderLayoutArea</c>; the regex below removes the whole div).
    ///
    /// <para>Renders the notice in English. Prefer
    /// <see cref="DisableKernelPlaceholder(string,string?)"/> — see the note there.</para>
    /// </summary>
    public static string DisableKernelPlaceholder(string html)
        => DisableKernelPlaceholder(html, locale: null);

    /// <summary>
    /// <see cref="DisableKernelPlaceholder(string)"/> in the VIEWER's language
    /// (<c>code.kernelDisabledNotice</c>).
    ///
    /// <para>🌍 This notice replaces the result area INSIDE the cell frame, in the middle of an
    /// author's page. It is platform-owned text, so under clause 1 of
    /// <see href="/Doc/Architecture/ChromeAndContentLanguage">Chrome and content language</see> it
    /// follows the VIEWER — it is not "as authored", and a bare English literal here is the
    /// "unowned string" that clause calls a bug. <paramref name="locale"/> is read explicitly off
    /// the viewer's <c>AccessContext</c> (<c>accessService.ViewerLocale()</c>); <c>null</c> falls
    /// back to English.</para>
    ///
    /// <para>Clause 2 does not apply: this is a sentence explaining an absence, not a control with
    /// a label, so there is no glyph that says the same thing.</para>
    /// </summary>
    public static string DisableKernelPlaceholder(string html, string? locale)
        => ReplaceKernelAreaDivs(html, Notice("markdown-kernel-disabled", "code.kernelDisabledNotice", locale));

    /// <summary>
    /// Replaces the kernel result areas with a static, NON-subscribing notice that execution was
    /// WITHHELD for this content (<c>code.executionWithheldNotice</c>, in the VIEWER's language).
    ///
    /// <para>For an executable block in a control that opted in (<c>MarkdownControl.ExecutesCode</c>)
    /// but that arrived AFTER the view's first render — a bound value any writer of that field
    /// controls. The view has an owner and a kernel could run; it declines because the block was not
    /// part of what the producer handed over. <see cref="DisableKernelPlaceholder(string,string?)"/>
    /// says "this view has no owning node", which is untrue there (MeshWeaver.Plugins#6748). Same
    /// shape as that notice: no <c>data-address</c>, so nothing subscribes.</para>
    /// </summary>
    /// <param name="html">The rendered markdown HTML.</param>
    /// <param name="locale">The viewer's locale; <c>null</c> falls back to English.</param>
    /// <returns>The HTML with every kernel result area replaced by the withheld notice.</returns>
    public static string WithheldKernelPlaceholder(string html, string? locale)
        => ReplaceKernelAreaDivs(html, Notice("markdown-kernel-withheld", "code.executionWithheldNotice", locale));

    /// <summary>
    /// Replaces the executable-code-block result areas with a static, NON-subscribing "starting"
    /// notice while the per-view Activity is being created + brought online. This is the gap the
    /// subscribe-before-create storm used to live in: until <see cref="CreateActivityAndSubmit"/>
    /// reports the activity routable (its <c>onReady</c> callback flips the view's <c>kernelReady</c>
    /// flag), the kernel area carries NO <c>data-address</c>, so the Blazor renderer mounts no
    /// <c>LayoutAreaView</c> and opens no subscription to the not-yet-created
    /// <c>{owner}/_Activity/markdown-{id}</c>. The notice keeps the absent case VISIBLE rather than
    /// blank, and once the activity is routable the view re-renders with the live area embedded.
    ///
    /// <para>Renders the notice in English. Prefer
    /// <see cref="PendingKernelPlaceholder(string,string?)"/> — see the note there.</para>
    /// </summary>
    public static string PendingKernelPlaceholder(string html)
        => PendingKernelPlaceholder(html, locale: null);

    /// <summary>
    /// <see cref="PendingKernelPlaceholder(string)"/> in the VIEWER's language
    /// (<c>code.kernelStarting</c>). Same ownership argument as
    /// <see cref="DisableKernelPlaceholder(string,string?)"/>: the notice renders inside the cell
    /// frame, it is the platform's own words, and it follows the viewer.
    /// <paramref name="locale"/> is read explicitly off the viewer's <c>AccessContext</c>;
    /// <c>null</c> falls back to English.
    /// </summary>
    public static string PendingKernelPlaceholder(string html, string? locale)
        => ReplaceKernelAreaDivs(html, Notice("markdown-kernel-pending", "code.kernelStarting", locale));

    /// <summary>
    /// The shared markup for the two static kernel notices: one styled div carrying
    /// <paramref name="cssClass"/> (which the Blazor tests and the stylesheet key off) around the
    /// catalog text for <paramref name="key"/> in <paramref name="locale"/>.
    ///
    /// <para>The text is HTML-ENCODED on the way in. A catalog value is data — a translator may
    /// legitimately write <c>&amp;</c> or an angle bracket — and this string is spliced straight
    /// into a rendered document, so encoding is what keeps a translation from being able to alter
    /// the markup around it.</para>
    /// </summary>
    private static string Notice(string cssClass, string key, string? locale) =>
        $"<div class=\"{cssClass}\" style=\"border:1px solid var(--neutral-stroke-rest,#d0d0d0);"
        + "background:var(--neutral-layer-2,#f5f5f5);color:var(--neutral-foreground-hint,#666);"
        + "padding:8px 12px;border-radius:4px;margin:8px 0;font-size:13px;\">"
        + System.Net.WebUtility.HtmlEncode(LocalizationCatalog.Get(key, locale))
        + "</div>";

    /// <summary>
    /// Replaces every kernel result-area div (identified by the placeholder address) with
    /// <paramref name="replacement"/>. The div is emitted single-line by
    /// <c>LayoutAreaMarkdownRenderer.GetLayoutAreaDiv</c>, so a targeted, non-greedy match is exact
    /// and never touches other layout-area divs. No-ops when the placeholder is absent.
    /// </summary>
    private static string ReplaceKernelAreaDivs(string html, string replacement)
    {
        if (string.IsNullOrEmpty(html)) return html;
        if (!html.Contains(ExecutableCodeBlockRenderer.KernelAddressPlaceholder)) return html;

        var pattern = "<div class='layout-area' data-address='"
            + System.Text.RegularExpressions.Regex.Escape(ExecutableCodeBlockRenderer.KernelAddressPlaceholder)
            + "'[^>]*></div>";
        return System.Text.RegularExpressions.Regex.Replace(html, pattern, replacement);
    }

    /// <summary>
    /// Splits rendered HTML (with kernel-address placeholders still embedded) into an ORDERED list of
    /// segments: each is either a plain HTML chunk (<c>SubmissionId == null</c>) or a kernel result-area
    /// marker (<c>Html == null</c>, <c>SubmissionId</c> = the executable block's submission id, i.e. the
    /// layout-area name the kernel writes its result into). A view pack that cannot host a nested view
    /// inside an HTML blob (the native MAUI pack — a <c>WebView</c> can't contain native children) uses
    /// this to render HTML chunks and live kernel areas side by side. Pure + unit-testable.
    /// <para>No placeholder present ⇒ a single <c>(html, null)</c> segment; empty input ⇒ empty list.
    /// The Blazor pack does NOT use this — it embeds the live area inline via the <c>RenderLayoutArea</c>
    /// render-tree path; the split is the framework-shared equivalent for non-Blazor view packs.</para>
    /// </summary>
    public static IReadOnlyList<(string? Html, string? SubmissionId)> SplitKernelResultAreas(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return Array.Empty<(string?, string?)>();
        if (!html.Contains(ExecutableCodeBlockRenderer.KernelAddressPlaceholder))
            return new (string?, string?)[] { (html, null) };

        // The div is emitted single-line by LayoutAreaMarkdownRenderer.GetLayoutAreaDiv as
        // <div class='layout-area' data-address='__KERNEL_ADDRESS__' data-area='{submissionId}' …></div>;
        // capture data-area (the submission id = the kernel's result-area name).
        var pattern = "<div class='layout-area' data-address='"
            + System.Text.RegularExpressions.Regex.Escape(ExecutableCodeBlockRenderer.KernelAddressPlaceholder)
            + "' data-area='([^']*)'[^>]*></div>";

        var segments = new List<(string? Html, string? SubmissionId)>();
        var lastIndex = 0;
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(html, pattern))
        {
            if (m.Index > lastIndex)
                segments.Add((html[lastIndex..m.Index], null));
            segments.Add((null, m.Groups[1].Value));
            lastIndex = m.Index + m.Length;
        }
        if (lastIndex < html.Length)
            segments.Add((html[lastIndex..], null));
        return segments;
    }

    /// <summary>
    /// Submits each code block to the target hub <em>in order</em>, waiting for
    /// the previous submission's <see cref="SubmitCodeResponse"/> before posting
    /// the next. Required for blocks that share REPL state: e.g. block #1 sets
    /// <c>var counter = 41;</c> and block #2 references <c>counter</c>; they
    /// must reach the kernel sequentially so block #2's
    /// <c>scriptState.ContinueWithAsync</c> sees block #1's variable.
    /// <para>
    /// The naive shape — <c>foreach Post</c> without waiting — leaves ordering to
    /// whatever order the posts happen to reach the kernel. The kernel itself
    /// serialises correctly: <c>KernelExecutor</c> runs submissions on a reactive
    /// serial queue (<c>Subject</c> + <c>Concat</c>, which subscribes the next
    /// submission only after the previous <c>Execute</c> completes and
    /// <c>scriptState</c> is assigned). But that guarantees order of ARRIVAL, not
    /// the order this pipeline intended, so posting without waiting can still let
    /// block #2 arrive before block #1 — surfaced as
    /// <c>error CS0103: The name 'counter' does not exist in the current
    /// context</c>.
    /// </para>
    /// <para>
    /// Caller is responsible for ensuring the target hub (typically a per-view
    /// Activity hub) exists — see <see cref="CreateActivityAndSubmit"/> for the
    /// production path that materialises the Activity first. Tests use this
    /// overload directly when the Activity is pre-created in fixture setup.
    /// </para>
    /// </summary>
    public static void SubmitCode(
        IMessageHub senderHub,
        Address target,
        IReadOnlyCollection<SubmitCodeRequest> submissions)
    {
        if (submissions.Count == 0) return;

        SubmitNext(senderHub, target, submissions.ToList(), index: 0);
    }

    private static void SubmitNext(
        IMessageHub senderHub,
        Address target,
        IReadOnlyList<SubmitCodeRequest> submissions,
        int index)
    {
        if (index >= submissions.Count) return;

        // Observe the response for this submission, then chain the next post off
        // its emission. The reactive chain stays cold; Subscribe is the side
        // effect that posts. Errors on a previous submission do NOT block
        // subsequent ones — the kernel is forgiving (compile errors render
        // inline) and skipping later blocks would silently drop user code.
        senderHub.Observe<SubmitCodeResponse>(
                submissions[index],
                o => o.WithTarget(target))
            .Take(1)
            .Subscribe(
                _ => SubmitNext(senderHub, target, submissions, index + 1),
                _ => SubmitNext(senderHub, target, submissions, index + 1));
    }

    /// <summary>
    /// Materialises a per-view Activity MeshNode (whose hub hosts the kernel
    /// handlers via <c>ActivityNodeType.HubConfiguration</c>) and posts each
    /// submission to the activity address. Replaces the legacy "post to
    /// `kernel/*` and let the mesh routing rule create a kernel hub" path.
    ///
    /// <para>Activity creation is fire-and-on-success: <c>meshService.CreateNode</c>
    /// returns an <see cref="IObservable{T}"/>; we subscribe and post the
    /// submissions when the create completes. If the create errors, the
    /// submissions are NOT posted — the error surfaces via the standard
    /// observable path.</para>
    /// </summary>
    /// <param name="senderHub">The hub that posts the code submissions and observes responses.</param>
    /// <param name="meshService">The mesh service used to create the per-view Activity node.</param>
    /// <param name="activityAddress">The address of the Activity hub that hosts the kernel and receives submissions.</param>
    /// <param name="ownerPath">The owning node path under which the Activity is created; must be non-empty for a routable activity.</param>
    /// <param name="kernelId">Identifier used to name the Activity node and its path.</param>
    /// <param name="submissions">The code submissions to post once the Activity is routable.</param>
    /// <param name="onReady">Invoked ONCE, on the create/subscribe thread, the moment the per-view
    /// Activity node has been created AND become routable — i.e. it is now safe for the GUI to embed
    /// the live kernel area and subscribe. The Blazor views pass a callback that flips their
    /// <c>kernelReady</c> flag and re-renders, so the <c>LayoutAreaView</c> subscription is opened
    /// only AFTER the activity exists (closing the subscribe-before-create race — see
    /// <see cref="RenderKernelResultAreas(string,string,bool,Address,string)"/>). Never fires if the
    /// activity fails to become routable;
    /// the view then keeps showing the non-subscribing "starting" placeholder.</param>
    /// <param name="onError">Invoked (on the subscribe thread) if the Activity never becomes routable
    /// — i.e. create or routing failed and the submissions were NOT posted. A view that has shown a
    /// non-subscribing "starting" placeholder uses this to surface the failure to the user (and to the
    /// activity log) instead of leaving an eternal spinner. Optional; Blazor callers rely on the
    /// kernel-area gate and pass nothing.</param>
    public static void CreateActivityAndSubmit(
        IMessageHub senderHub,
        IMeshService meshService,
        Address activityAddress,
        string? ownerPath,
        string kernelId,
        IReadOnlyCollection<SubmitCodeRequest> submissions,
        Action? onReady = null,
        Action<Exception>? onError = null)
    {
        var activityNamespace = string.IsNullOrEmpty(ownerPath)
            ? "_Activity"
            : $"{ownerPath}/_Activity";
        var activityPath = $"{activityNamespace}/markdown-{kernelId}";
        var activityNode = new MeshNode($"markdown-{kernelId}", activityNamespace)
        {
            Name = $"Markdown view {kernelId[..Math.Min(8, kernelId.Length)]}",
            NodeType = "Activity",
            MainNode = ownerPath ?? string.Empty,
            State = MeshNodeState.Active,
            Content = new ActivityLog("MarkdownExecution")
            {
                Id = $"markdown-{kernelId}",
                HubPath = ownerPath ?? string.Empty,
                Status = ActivityStatus.Running
            }
        };

        // 🚨 Fail fast at the SOURCE. An empty owner produces a bare `_Activity/markdown-{id}` —
        // a top-level / ownerless activity with no per-node hub to route to, so the kernel
        // SubmitCodeRequest below and every progress subscriber NotFound-storm the router. The
        // markdown views must never call this without a real owner (they gate on owner and render
        // a notice instead — see DisableKernelPlaceholder); this throw is the backstop that turns
        // any future ownerless caller into a loud, hunt-friendly exception rather than a storm.
        ActivityNodeGuard.EnsureOwned(activityNode);

        var logger = senderHub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MarkdownExecution");

        // Create the per-view Activity node, then WAIT until it is actually ROUTABLE before posting the
        // submissions. CreateNode completing means the node is PERSISTED — NOT that its per-node Activity hub
        // is registered with the router yet. Posting SubmitCodeRequest in that gap routes to a non-existent
        // address ("No node found at …/_Activity/markdown-…"). The node's own stream is served BY that hub,
        // so its first emission proves the hub is live and routable. The create/routing error is SURFACED,
        // never swallowed (a swallowed kernel-unavailable was the old bug; see RoutingServiceBase NotFound).
        //
        // 🚨 Gated on an EXACT-PATH query first, never a bare exact-path subscribe straight off CreateNode,
        // and never a children LISTING of the namespace. "Persisted" and "routable" are different facts
        // (Systemorph/MeshWeaver#2229 item A: "the create SUCCEEDS and the REPLY is lost" / an authoritative
        // read route that can answer NotFound for a path whose write already landed, for minutes under
        // load). An exact-path GetMeshNodeStream hitting that NotFound TERMINATES the stream with an error
        // rather than waiting — which is exactly the interactive kernel silently never activating that this
        // method exists to avoid.
        //
        // `path:{x}` with no `scope:` qualifier is QueryScope.Exact, whose contract for an absent path is
        // "answered ZERO ROWS with no error" — empty-on-absent, no routing NotFound, no storm-breaker
        // window, same as a listing. UNLIKE a `scope:children …` listing of `activityNamespace`, it cannot
        // page past the one row it can return — `_Activity` is explicitly un-pruned (StaticRepoImport.md),
        // so it grows without bound, and a listing anchored at the CONTAINER can miss this activity once
        // the owner has enough of them (the same silent never-activates this fix exists to remove,
        // reintroduced by a rarer route). See PackageInstaller.WaitForGating and CqrsAndContentAccess.md →
        // "An OPTIONAL node".
        //
        // No `select:` projection: MeshNode.Path is COMPUTED (Namespace + "/" + Id), so a projection
        // omitting either input yields an empty path — the query below relies on Count, not a path
        // comparison, but the same trap applies to any `select:` added here later.
        meshService.CreateNode(activityNode)
            .SelectMany(_ => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(
                    $"path:{activityPath} nodeType:Activity"))
                .Where(change => change.Items.Count > 0)
                .Take(1)
                .SelectMany(_ => senderHub.GetMeshNodeStream(activityPath))
                .Where(node => node is not null)
                .Take(1)
                .Timeout(TimeSpan.FromSeconds(15)))
            .Subscribe(
                _ =>
                {
                    // The activity is now routable. Signal the GUI it is safe to embed the live
                    // kernel area + subscribe (closing the subscribe-before-create race) BEFORE
                    // posting the submissions; the area stream replays current state to the late
                    // subscriber, so ordering vs. SubmitCode is not load-bearing.
                    onReady?.Invoke();
                    SubmitCode(senderHub, activityAddress, submissions);
                },
                ex =>
                {
                    logger?.LogWarning(ex,
                        "Markdown kernel activity {Path} did not become routable; code submissions not posted",
                        activityPath);
                    onError?.Invoke(ex);
                });
    }

    private static IReadOnlyList<SubmitCodeRequest>? ExtractSubmissions(MarkdownDocument document)
    {
        var blocks = document.Descendants<ExecutableCodeBlock>().ToList();
        if (blocks.Count == 0) return null;

        var submissions = new List<SubmitCodeRequest>(blocks.Count);
        foreach (var block in blocks)
        {
            block.Initialize();
            if (block.SubmitCode is { } s) submissions.Add(s);
        }
        return submissions.Count > 0 ? submissions : null;
    }
}

/// <summary>
/// The result of rendering markdown: the produced HTML plus any extracted executable code submissions.
/// </summary>
/// <param name="Html">The rendered HTML (with kernel-address placeholders still embedded).</param>
/// <param name="CodeSubmissions">The executable code submissions found in the document, or null if none.</param>
public sealed record MarkdownRenderResult(
    string Html,
    IReadOnlyList<SubmitCodeRequest>? CodeSubmissions);
