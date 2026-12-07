using System.Collections.Immutable;

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// A rectangle of an image, in that image's pixels: the part an edit may change. Implementations
/// CLAMP it into the picture (a rectangle that overshoots an edge keeps its in-picture part); they
/// never widen it, and refuse with OnError when the picture's size cannot be read to apply it.
/// </summary>
/// <param name="X">Left edge.</param>
/// <param name="Y">Top edge.</param>
/// <param name="Width">Width, at least 1.</param>
/// <param name="Height">Height, at least 1.</param>
public sealed record ImageRegion(int X, int Y, int Width, int Height);

/// <summary>
/// One request to change an existing picture by instruction ("replace the word X with Y, same style").
/// </summary>
/// <param name="Image">The picture's encoded bytes (PNG, JPEG or WebP).</param>
/// <param name="MediaType">Its MIME type, e.g. <c>image/png</c>.</param>
/// <param name="Prompt">What to change.</param>
/// <param name="Region">The part that may change; null lets the model change the whole picture. The
/// rest of the picture is context. A backend turns it into its own mask format.</param>
/// <param name="Candidates">How many alternative results to return; implementations clamp it into 1–4.</param>
/// <param name="ModelId">An explicit model path or id; the first image model when null.</param>
public sealed record ImageEditRequest(
    byte[] Image,
    string MediaType,
    string Prompt,
    ImageRegion? Region = null,
    int Candidates = 1,
    string? ModelId = null);

/// <summary>
/// Changes an existing raster picture by instruction, using a configured image model — the
/// counterpart to <see cref="IImageGenerator"/>, which only creates pictures from text.
/// <para><b>The contract is deliberately vendor-neutral.</b> A region is a rectangle in the input's
/// pixels, not a provider's mask file, and nothing here names a provider option: each backend
/// (Azure OpenAI, OpenAI or an OpenAI-compatible server such as a self-hosted model) translates it.
/// Callers must not rely on the model leaving pixels outside <see cref="ImageEditRequest.Region"/>
/// untouched, nor on the result having the input's size — a caller that needs that pastes the
/// region back into its original itself.</para>
/// </summary>
public interface IImageEditor
{
    /// <summary>
    /// Edits the picture. Emits once with the results (at least one) on success; OnError when no image
    /// model is configured, the provider cannot edit, or the request fails.
    /// </summary>
    /// <param name="request">The picture, the instruction and the region.</param>
    /// <param name="ct">Cancels the underlying HTTP round.</param>
    IObservable<ImmutableList<GeneratedImage>> EditImage(ImageEditRequest request, CancellationToken ct = default);
}
