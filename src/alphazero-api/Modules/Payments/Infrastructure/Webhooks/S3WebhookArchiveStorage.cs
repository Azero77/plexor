using System.Net;
using AlphaZero.Modules.Payments.Application.Webhooks;
using Amazon.S3;
using Amazon.S3.Model;

namespace AlphaZero.Modules.Payments.Infrastructure.Webhooks;

public sealed class S3WebhookArchiveStorage(IAmazonS3 s3Client, WebhookArchiveOptions options)
    : IWebhookArchiveStorage
{
    public async Task PutAsync(
        string objectKey,
        byte[] utf8Bytes,
        string sha256Hex,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.BucketName))
            throw new InvalidOperationException("Payments:Archive:BucketName must be configured before archiving webhooks.");

        var checksumBase64 = Convert.ToBase64String(Convert.FromHexString(sha256Hex));
        using var stream = new MemoryStream(utf8Bytes, writable: false);

        var request = new PutObjectRequest
        {
            BucketName = options.BucketName,
            Key = objectKey,
            InputStream = stream,
            ContentType = "application/json",
            ChecksumSHA256 = checksumBase64,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256
        };

        await s3Client.PutObjectAsync(request, cancellationToken);
    }

    public async Task<WebhookArchiveObjectResult?> GetAsync(
        string objectKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.BucketName))
            throw new InvalidOperationException("Payments:Archive:BucketName must be configured before reading archived webhooks.");

        try
        {
            using var response = await s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = options.BucketName,
                Key = objectKey,
                ChecksumMode = ChecksumMode.ENABLED
            }, cancellationToken);

            await using var memoryStream = new MemoryStream();
            await response.ResponseStream.CopyToAsync(memoryStream, cancellationToken);
            return new WebhookArchiveObjectResult(memoryStream.ToArray(), response.ChecksumSHA256);
        }
        catch (AmazonS3Exception ex) when (
            string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
            || ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
