namespace AlphaZero.Modules.Documents.Application.Services;

public interface IDocumentStorageService
{
    Task<string> GenerateUploadPresignedUrlAsync(string key, string contentType, TimeSpan expiresIn, Dictionary<string, string>? metadata = null, bool isPublic = false);
    Task<string> GenerateDownloadPresignedUrlAsync(string key, string fileName, TimeSpan expiresIn, string? contentType = null);
    Task DeleteObjectAsync(string key, CancellationToken cancellationToken = default);
}
