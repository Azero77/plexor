using Aspire.Hosting;
using Microsoft.Extensions.Configuration;
using Projects;

var builder = DistributedApplication.CreateBuilder(args);

var emulatorEndpointEnv = Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
var useAwsEmulator = builder.Configuration.GetValue<bool>("AWS:UseEmulator")
    || (!string.IsNullOrWhiteSpace(emulatorEndpointEnv)
        && Uri.TryCreate(emulatorEndpointEnv, UriKind.Absolute, out var parsedEndpoint)
        && parsedEndpoint.IsLoopback);

var emulatorEndpoint = (!string.IsNullOrWhiteSpace(emulatorEndpointEnv)
        ? emulatorEndpointEnv
        : builder.Configuration["AWS:ServiceURL"] ?? "https://127.0.0.1:9297")
    .TrimEnd('/');

var emulatorRegionName = Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1";
var awsSdkConfig = useAwsEmulator
    ? builder.AddAWSSDKConfig().WithRegion(Amazon.RegionEndpoint.GetBySystemName(emulatorRegionName))
    : builder.AddAWSSDKConfig().WithRegion(Amazon.RegionEndpoint.EUNorth1);

var storageStackOutputs = useAwsEmulator
    ? null
    : builder.AddAWSCloudFormationStack("AlphaZeroStorageStack")
        .WithReference(awsSdkConfig);

var pipelineStackOutputs = useAwsEmulator
    ? null
    : builder.AddAWSCloudFormationStack("AlphaZeroVideoPipelineStack")
        .WithReference(awsSdkConfig);

var videoCdnDomain = builder.Configuration["CdnDomains:VideoCdnDomain"] ?? "";
var documentPrivateCdnDomain = builder.Configuration["CdnDomains:DocumentPrivateCdnDomain"] ?? "";
var documentPublicCdnDomain = builder.Configuration["DocumentPublicCdnDomain"] ?? "";

var postgres = builder.AddPostgres("postgres")
    .WithImage("postgis/postgis:16-3.5-alpine")
    .WithPgAdmin(cfg => cfg.WithImage("dpage/pgadmin4:snapshot"))
    .WithDataVolume(isReadOnly: false);
var db = postgres.AddDatabase("alphazerodb");

var resendApiKey = builder.Configuration["EmailSettings:ResendApiKey"] ?? "";
var googleClientId = builder.Configuration["Authentication:GoogleClientId"] ?? "";
var googleClientSecret = builder.Configuration["Authentication:GoogleClientSecret"] ?? "";

var keycloakDb = postgres.AddDatabase("idsrvDb");
var keyCloak = builder.AddKeycloakContainer("idsrv")
    .WithImport("KeycloakConfiguration.development.json")
    .WithPostgresDatabase(keycloakDb)
    .WithEnvironment("RESEND_API_KEY", resendApiKey)
    .WithEnvironment("GOOGLE_CLIENT_ID", googleClientId)
    .WithEnvironment("GOOGLE_CLIENT_SECRET", googleClientSecret);

var keycloakHttp = keyCloak.GetEndpoint("http");

var api = builder.AddProject<Projects.AlphaZero_API>("alphazero-api")
    .WithReference(awsSdkConfig)
    .WithReference(db)
    .WaitFor(db)
    .WithReference(keyCloak)
    .WithEnvironment("Authentication__AuthorizationUrl",
        ReferenceExpression.Create($"{keycloakHttp}/realms/alpha-zero/protocol/openid-connect/auth"))
    .WithEnvironment("Authentication__TokenUrl",
        ReferenceExpression.Create($"{keycloakHttp}/realms/alpha-zero/protocol/openid-connect/token"))
    .WithEnvironment("Authentication__Authority", ReferenceExpression.Create($"{keycloakHttp}/realms/alpha-zero"))
    .WithEnvironment("AWS__Resources__VideoCdnDomain", videoCdnDomain)
    .WithEnvironment("AWS__Resources__DocumentPublicCdnDomain" , documentPublicCdnDomain)
    .WithEnvironment("AWS__Resources__DocumentPrivateCdnDomain",  documentPrivateCdnDomain);

if (useAwsEmulator)
{
    api.WithEnvironment("AWS__UseEmulator", "true")
       .WithEnvironment("AWS__ServiceURL", emulatorEndpoint)
       .WithEnvironment("AWS__Region", emulatorRegionName)
       .WithEnvironment("AWS__Resources__VideosInputS3__BucketName", "alphazero-raw-uploads-dev")
       .WithEnvironment("AWS__Resources__DocumentInputS3Private__BucketName", "alphazero-docs-in-private-dev")
       .WithEnvironment("AWS__Resources__DocumentInputS3Public__BucketName", "alphazero-docs-in-public-dev")
       .WithEnvironment("AWS__Resources__TransientS3__BucketName", "alphazero-transient-processing-dev")
       .WithEnvironment("AWS__Resources__VideoPublishedQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/VideoPublishedQueue-dev")
       .WithEnvironment("AWS__Resources__VideoFailedQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/VideoProcessingFailedQueue-dev")
       .WithEnvironment("AWS__Resources__VideoProgressQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/VideoProcessingProgressQueue-dev")
       .WithEnvironment("AWS__Resources__DocumentUploadedQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/DocumentUploadedQueue-dev")
       .WithEnvironment("AWS__Resources__DocumentProcessingCompletedQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/DocumentProcessingCompletedQueue-dev")
       .WithEnvironment("AWS__Resources__DocumentProcessingFailedQueue__QueueUrl", $"{emulatorEndpoint}/000000000000/DocumentProcessingFaultedQueue-dev")
       .WithEnvironment("AWS__Resources__MediaConvertRoleArn", "arn:aws:iam::000000000000:role/Aspire-Mediaconvert-Role")
       .WithEnvironment("AWS__Resources__MediaConvertKeyKMSArn", "arn:aws:kms:us-east-1:000000000000:key/00000000-0000-0000-0000-000000000000")
       .WithEnvironment("AWS__Resources__StepFunctionArn", "arn:aws:states:us-east-1:000000000000:stateMachine:AlphaZeroVideoPipeline");
    ApplyEmulatorEnvironment(api, emulatorEndpoint, emulatorRegionName);
}
else
{
    var storage = storageStackOutputs!;
    var pipeline = pipelineStackOutputs!;
    api.WithEnvironment("AWS__Resources__VideosInputS3__BucketName", storage.GetOutput("VideosInputS3Bucket"))
       .WithEnvironment("AWS__Resources__DocumentInputS3Private__BucketName",
           storage.GetOutput("DocumentInputS3BucketNamePrivate"))
       .WithEnvironment("AWS__Resources__DocumentInputS3Public__BucketName",
           storage.GetOutput("DocumentInputS3BucketNamePublic"))
       .WithEnvironment("AWS__Resources__TransientS3__BucketName", storage.GetOutput("TransientS3BucketName"))
       .WithEnvironment("AWS__Resources__VideoPublishedQueue__QueueUrl",
           storage.GetOutput("VideoPublishedQueueUrl"))
       .WithEnvironment("AWS__Resources__VideoFailedQueue__QueueUrl", storage.GetOutput("VideoFailedQueueUrl"))
       .WithEnvironment("AWS__Resources__VideoProgressQueue__QueueUrl",
           storage.GetOutput("VideoProgressQueueUrl"))
       .WithEnvironment("AWS__Resources__DocumentUploadedQueue__QueueUrl",
           storage.GetOutput("DocumentUploadedQueueUrl"))
       .WithEnvironment("AWS__Resources__DocumentProcessingCompletedQueue__QueueUrl",
           storage.GetOutput("DocumentProcessingCompletedQueueUrl"))
       .WithEnvironment("AWS__Resources__DocumentProcessingFailedQueue__QueueUrl",
           storage.GetOutput("DocumentProcessingFaultedQueueUrl"))
       .WithEnvironment("AWS__Resources__MediaConvertRoleArn", storage.GetOutput("MediaConvertRoleArnOutput"))
       .WithEnvironment("AWS__Resources__MediaConvertKeyKMSArn",
           storage.GetOutput("MediaConvertKeyKMSArnOutput"))
       .WithEnvironment("AWS__Resources__StepFunctionArn", pipeline.GetOutput("StepFunctionArnOutput"));
}
    

#pragma warning disable ASPIRE001

var s3EventParser = builder.AddAWSLambdaFunction<Projects.S3VideoCreatedEventParser>("alphazero-s3EventParser", "AlphaZero.S3VideoCreatedEventParser::AlphaZero.S3VideoCreatedEventParser.Function::FunctionHandler");
var videoAnalyzer = builder.AddAWSLambdaFunction<Projects.AlphaZero_VideoAnalyzer>("video-analyzer", "AlphaZero.VideoAnalyzer::AlphaZero.VideoAnalyzer.Function::FunctionHandler")
    .WithReference(awsSdkConfig);

var jobPreparer = builder.AddAWSLambdaFunction<Projects.AlphaZero_JobPreparer>("job-preparer", "AlphaZero.JobPreparer::AlphaZero.JobPreparer.Function::FunctionHandler")
    .WithReference(awsSdkConfig);

if (useAwsEmulator)
{
    videoAnalyzer.WithEnvironment("AWS__Resources__VideosInputS3__BucketName", "alphazero-raw-uploads-dev");
    jobPreparer.WithEnvironment("AWS__Resources__TransientS3__BucketName", "alphazero-transient-processing-dev");
    ApplyEmulatorEnvironment(s3EventParser, emulatorEndpoint, emulatorRegionName);
    ApplyEmulatorEnvironment(videoAnalyzer, emulatorEndpoint, emulatorRegionName);
    ApplyEmulatorEnvironment(jobPreparer, emulatorEndpoint, emulatorRegionName);
}
else
{
    var storage = storageStackOutputs!;
    videoAnalyzer.WithEnvironment("AWS__Resources__VideosInputS3__BucketName", storage.GetOutput("VideosInputS3Bucket"));
    jobPreparer.WithEnvironment("AWS__Resources__TransientS3__BucketName", storage.GetOutput("TransientS3BucketName"));
}

builder.Build().Run();

static void ApplyEmulatorEnvironment<T>(IResourceBuilder<T> resource, string emulatorEndpoint, string region)
    where T : IResourceWithEnvironment
{
    resource.WithEnvironment("AWS_ENDPOINT_URL", emulatorEndpoint)
            .WithEnvironment("AWS_EC2_METADATA_DISABLED", "true")
            .WithEnvironment("AWS_REGION", region)
            .WithEnvironment("AWS_DEFAULT_REGION", region);

    foreach (var name in new[]
    {
        "AWS_SHARED_CREDENTIALS_FILE",
        "AWS_CONFIG_FILE",
        "AWS_CA_BUNDLE",
        "SSL_CERT_FILE"
    })
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(value))
        {
            resource.WithEnvironment(name, value);
        }
    }
}
