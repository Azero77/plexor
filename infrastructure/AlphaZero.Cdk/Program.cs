using Amazon.CDK;
using AlphaZero.Cdk.Stacks;

namespace AlphaZero.Cdk;

public static class Program
{
    public static void Main(string[] args)
    {
        var app = new App();

        var env = new Amazon.CDK.Environment
        {
            Account = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_ACCOUNT"),
            Region = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_REGION")
        };

        var endpoint = System.Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
        var isEmulator = Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) && endpointUri.IsLoopback;
        var environmentName = app.Node.TryGetContext("environment") as string ?? (isEmulator ? "dev" : "prod");

        var storageStack = new StorageStack(app, "AlphaZeroStorageStack", new StorageStackProps
        {
            Environment = environmentName,
            Env = env
        });

        new VideoPipelineStack(app, "AlphaZeroVideoPipelineStack", new VideoPipelineStackProps
        {
            Storage = storageStack,
            Env = env
        });

        new ImagePipelineStack(app, "AlphaZeroImagePipelineStack", new ImagePipelineStackProps
        {
            Storage = storageStack,
            Env = env
        });

        var rdsInstanceId = app.Node.TryGetContext("rdsInstanceIdentifier") as string;
        new PaymentsObservabilityStack(app, "AlphaZeroPaymentsObservabilityStack", new PaymentsObservabilityStackProps
        {
            Environment = environmentName,
            RdsInstanceIdentifier = rdsInstanceId,
            Env = env
        });

        app.Synth();
    }
}
