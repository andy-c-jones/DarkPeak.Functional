using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>A client and a bucket the tests may use, and the way to clean up after them.</summary>
internal sealed record S3Target(AmazonS3Client Client, string Bucket)
{
    public S3ObjectStore CreateStore(Action<S3ObjectStoreOptions>? configure = null)
    {
        var options = new S3ObjectStoreOptions { Client = Client, Bucket = Bucket };
        configure?.Invoke(options);
        return new S3ObjectStore(options);
    }

    /// <summary>Aborts the multipart uploads and deletes the objects under <paramref name="prefix"/>, and nothing else.</summary>
    public async Task CleanUpAsync(string prefix)
    {
        string? keyMarker = null;
        string? uploadMarker = null;
        do
        {
            var uploads = await Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName = Bucket,
                Prefix = prefix,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadMarker,
            });
            foreach (var upload in uploads.MultipartUploads ?? [])
            {
                await Client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = upload.Key,
                    UploadId = upload.UploadId,
                });
            }

            keyMarker = uploads.IsTruncated == true ? uploads.NextKeyMarker : null;
            uploadMarker = uploads.IsTruncated == true ? uploads.NextUploadIdMarker : null;
        }
        while (keyMarker is not null || uploadMarker is not null);

        string? token = null;
        do
        {
            var page = await Client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = Bucket,
                Prefix = prefix,
                ContinuationToken = token,
            });
            var keys = (page.S3Objects ?? []).Select(o => new KeyVersion { Key = o.Key }).ToList();
            if (keys.Count > 0)
            {
                await Client.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = Bucket, Objects = keys, Quiet = true });
            }

            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (token is not null);
    }
}

/// <summary>
/// The settings of the two opt-in runs that talk to a real S3 API. Nothing here is read unless the matching gate is
/// set, so an ordinary <c>dotnet test</c> never opens a connection.
/// </summary>
internal static class S3TestEnvironment
{
    /// <summary>The endpoint of an S3-compatible emulator, such as <c>http://localhost:9000</c>. Setting it opts in to the emulator run.</summary>
    public const string EmulatorEndpointVariable = "DARKPEAK_S3_EMULATOR_ENDPOINT";

    /// <summary>The bucket the emulator run uses. It is created when missing. Defaults to <c>darkpeak-storage-tests</c>.</summary>
    public const string EmulatorBucketVariable = "DARKPEAK_S3_EMULATOR_BUCKET";

    /// <summary>The emulator's access key. Defaults to <c>test</c>.</summary>
    public const string EmulatorAccessKeyVariable = "DARKPEAK_S3_EMULATOR_ACCESS_KEY";

    /// <summary>The emulator's secret key. Defaults to <c>test</c>.</summary>
    public const string EmulatorSecretKeyVariable = "DARKPEAK_S3_EMULATOR_SECRET_KEY";

    /// <summary>The signing region of the emulator run. Defaults to <c>us-east-1</c>.</summary>
    public const string EmulatorRegionVariable = "DARKPEAK_S3_EMULATOR_REGION";

    /// <summary>Set to <c>1</c> for an emulator that rejects the SDK's default checksums, so the client sends them only when S3 requires them. Over plain HTTP the SDK then signs multipart parts in a form that the gateway used to check this (versitygw) closed the connection on, so try it only if the default fails.</summary>
    public const string EmulatorWhenRequiredVariable = "DARKPEAK_S3_EMULATOR_WHEN_REQUIRED";

    /// <summary>Set to <c>1</c> for an emulator that stores objects as files, such as the POSIX backend of a gateway: it cannot hold <c>a</c> and <c>a/b</c> together, so the suite then expects the conflict instead of S3's flat namespace.</summary>
    public const string EmulatorPrefixConflictVariable = "DARKPEAK_S3_EMULATOR_PREFIX_CONFLICT";

    /// <summary>The bucket of the real-cloud parity run. Required when <c>DARKPEAK_STORAGE_PARITY</c> is on.</summary>
    public const string ParityBucketVariable = "DARKPEAK_S3_PARITY_BUCKET";

    /// <summary>The region of the parity bucket. Defaults to the SDK's own resolution (<c>AWS_REGION</c>, the profile).</summary>
    public const string ParityRegionVariable = "DARKPEAK_S3_PARITY_REGION";

    /// <summary>The access key of a principal that may read, write and delete but not list the parity bucket. Setting it opts in to the no-list checks.</summary>
    public const string ParityNoListAccessKeyVariable = "DARKPEAK_S3_PARITY_NOLIST_ACCESS_KEY";

    /// <summary>The secret key of the no-list principal.</summary>
    public const string ParityNoListSecretKeyVariable = "DARKPEAK_S3_PARITY_NOLIST_SECRET_KEY";

    /// <summary>The session token of the no-list principal, when its credentials are temporary.</summary>
    public const string ParityNoListSessionTokenVariable = "DARKPEAK_S3_PARITY_NOLIST_SESSION_TOKEN";

    public static bool EmulatorEnabled => StorageParity.Optional(EmulatorEndpointVariable) is not null;

    public static async Task<S3Target> CreateEmulatorTargetAsync()
    {
        var bucket = StorageParity.Optional(EmulatorBucketVariable) ?? "darkpeak-storage-tests";
        var whenRequired = StorageParity.Optional(EmulatorWhenRequiredVariable) is "1" or "true";
        var config = new AmazonS3Config
        {
            ServiceURL = StorageParity.Require(EmulatorEndpointVariable),
            ForcePathStyle = true,
            AuthenticationRegion = StorageParity.Optional(EmulatorRegionVariable) ?? "us-east-1",
        };
        if (whenRequired)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }

        var credentials = new BasicAWSCredentials(
            StorageParity.Optional(EmulatorAccessKeyVariable) ?? "test",
            StorageParity.Optional(EmulatorSecretKeyVariable) ?? "test");
        var client = new AmazonS3Client(credentials, config);

        try
        {
            await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        }
        catch (AmazonS3Exception e) when (e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
        }

        return new S3Target(client, bucket);
    }

    /// <summary>The bucket named by <see cref="ParityBucketVariable"/>, through the SDK's default credential chain.</summary>
    public static S3Target CreateParityTarget()
    {
        var bucket = StorageParity.Require(ParityBucketVariable);
        var client = StorageParity.Optional(ParityRegionVariable) is { } region
            ? new AmazonS3Client(RegionEndpoint.GetBySystemName(region))
            : new AmazonS3Client();
        return new S3Target(client, bucket);
    }

    /// <summary>The same bucket, as the principal that cannot list it, or <c>null</c> when none is configured.</summary>
    public static S3Target? CreateParityNoListTarget()
    {
        if (StorageParity.Optional(ParityNoListAccessKeyVariable) is not { } accessKey)
        {
            return null;
        }

        var secretKey = StorageParity.Require(ParityNoListSecretKeyVariable);
        AWSCredentials credentials = StorageParity.Optional(ParityNoListSessionTokenVariable) is { } token
            ? new SessionAWSCredentials(accessKey, secretKey, token)
            : new BasicAWSCredentials(accessKey, secretKey);
        var bucket = StorageParity.Require(ParityBucketVariable);
        var client = StorageParity.Optional(ParityRegionVariable) is { } region
            ? new AmazonS3Client(credentials, RegionEndpoint.GetBySystemName(region))
            : new AmazonS3Client(credentials);
        return new S3Target(client, bucket);
    }
}
