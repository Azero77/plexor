using Aspire.Hosting;
using Microsoft.Extensions.Configuration;
using Projects;

var builder = DistributedApplication.CreateBuilder(args);

// Picks up AWS_REGION from the emulator shell, or defaults to eu-north-1 for real AWS
var regionName = Environment.GetEnvironmentVariable("AWS_REGION") ?? "eu-north-1";
var awsSdkConfig = builder.AddAWSSDKConfig()
    .WithRegion(Amazon.RegionEndpoint.GetBySystemName(regionName));

// Reads outputs from whichever endpoint AWS_ENDPOINT_URL points to (emulator or real AWS)
var storage = builder.AddAWSCloudFormationStack("AlphaZeroStorageStack")
    .WithReference(awsSdkConfig);

var pipeline = builder.AddAWSCloudFormationStack("AlphaZeroVideoPipelineStack")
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
    .WithImage("keycloak/keycloak:26.8")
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
    .WithEnvironment("AWS__Resources__DocumentPublicCdnDomain", documentPublicCdnDomain)
    .WithEnvironment("AWS__Resources__DocumentPrivateCdnDomain", documentPrivateCdnDomain)
    .WithEnvironment("AWS__Resources__VideosInputS3__BucketName", storage.GetOutput("VideosInputS3Bucket"))
    .WithEnvironment("AWS__Resources__DocumentInputS3Private__BucketName", storage.GetOutput("DocumentInputS3BucketNamePrivate"))
    .WithEnvironment("AWS__Resources__DocumentInputS3Public__BucketName", storage.GetOutput("DocumentInputS3BucketNamePublic"))
    .WithEnvironment("AWS__Resources__TransientS3__BucketName", storage.GetOutput("TransientS3BucketName"))
    .WithEnvironment("AWS__Resources__VideoPublishedQueue__QueueUrl", storage.GetOutput("VideoPublishedQueueUrl"))
    .WithEnvironment("AWS__Resources__VideoFailedQueue__QueueUrl", storage.GetOutput("VideoFailedQueueUrl"))
    .WithEnvironment("AWS__Resources__VideoProgressQueue__QueueUrl", storage.GetOutput("VideoProgressQueueUrl"))
    .WithEnvironment("AWS__Resources__DocumentUploadedQueue__QueueUrl", storage.GetOutput("DocumentUploadedQueueUrl"))
    .WithEnvironment("AWS__Resources__DocumentProcessingCompletedQueue__QueueUrl", storage.GetOutput("DocumentProcessingCompletedQueueUrl"))
    .WithEnvironment("AWS__Resources__DocumentProcessingFailedQueue__QueueUrl", storage.GetOutput("DocumentProcessingFaultedQueueUrl"))
    .WithEnvironment("AWS__Resources__MediaConvertRoleArn", storage.GetOutput("MediaConvertRoleArnOutput"))
    .WithEnvironment("AWS__Resources__MediaConvertKeyKMSArn", storage.GetOutput("MediaConvertKeyKMSArnOutput"))
    .WithEnvironment("AWS__Resources__StepFunctionArn", pipeline.GetOutput("StepFunctionArnOutput"));

#pragma warning disable ASPIRE001

var s3EventParser = builder.AddAWSLambdaFunction<Projects.S3VideoCreatedEventParser>(
    "alphazero-s3EventParser",
    "AlphaZero.S3VideoCreatedEventParser::AlphaZero.S3VideoCreatedEventParser.Function::FunctionHandler");

var videoAnalyzer = builder.AddAWSLambdaFunction<Projects.AlphaZero_VideoAnalyzer>(
    "video-analyzer",
    "AlphaZero.VideoAnalyzer::AlphaZero.VideoAnalyzer.Function::FunctionHandler")
    .WithReference(awsSdkConfig)
    .WithEnvironment("AWS__Resources__VideosInputS3__BucketName", storage.GetOutput("VideosInputS3Bucket"));

var jobPreparer = builder.AddAWSLambdaFunction<Projects.AlphaZero_JobPreparer>(
    "job-preparer",
    "AlphaZero.JobPreparer::AlphaZero.JobPreparer.Function::FunctionHandler")
    .WithReference(awsSdkConfig)
    .WithEnvironment("AWS__Resources__TransientS3__BucketName", storage.GetOutput("TransientS3BucketName"));

builder.Build().Run();
