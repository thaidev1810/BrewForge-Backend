namespace BrewForge.Application.Abstractions;

/// <summary>Checks bounded image content can actually decode before it enters storage.</summary>
public interface IImageContentValidator
{
    void Validate(Stream content, CancellationToken cancellationToken);
}
