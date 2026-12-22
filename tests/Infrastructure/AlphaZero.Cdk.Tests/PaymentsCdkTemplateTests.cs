using AlphaZero.Cdk.Stacks;
using Amazon.CDK;
using Amazon.CDK.Assertions;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Cdk.Tests;

public sealed class PaymentsCdkTemplateTests
{
    [Fact]
    public void StorageStack_configures_PaymentsWebhookArchiveBucket_per_ADR_0015()
    {
        var app = new App();
        var stack = new StorageStack(app, "TestStorageStack", new StorageStackProps
        {
            Environment = "prod",
            EnablePaymentsWebhookArchiveObjectLock = true
        });

        var template = Template.FromStack(stack);

        template.HasResourceProperties("AWS::S3::Bucket", new Dictionary<string, object>
        {
            ["BucketName"] = "alphazero-payments-webhook-archive-prod",
            ["ObjectLockEnabled"] = true,
            ["ObjectLockConfiguration"] = new Dictionary<string, object>
            {
                ["ObjectLockEnabled"] = "Enabled",
                ["Rule"] = new Dictionary<string, object>
                {
                    ["DefaultRetention"] = new Dictionary<string, object>
                    {
                        ["Mode"] = "GOVERNANCE",
                        ["Days"] = 90
                    }
                }
            },
            ["VersioningConfiguration"] = new Dictionary<string, object>
            {
                ["Status"] = "Enabled"
            },
            ["PublicAccessBlockConfiguration"] = new Dictionary<string, object>
            {
                ["BlockPublicAcls"] = true,
                ["BlockPublicPolicy"] = true,
                ["IgnorePublicAcls"] = true,
                ["RestrictPublicBuckets"] = true
            },
            ["BucketEncryption"] = new Dictionary<string, object>
            {
                ["ServerSideEncryptionConfiguration"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["ServerSideEncryptionByDefault"] = new Dictionary<string, object>
                        {
                            ["SSEAlgorithm"] = "AES256"
                        }
                    }
                }
            },
            ["LifecycleConfiguration"] = new Dictionary<string, object>
            {
                ["Rules"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["Id"] = "ExpireScrubbedWebhookArchivesAfter90Days",
                        ["Status"] = "Enabled",
                        ["ExpirationInDays"] = 90,
                        ["NoncurrentVersionExpiration"] = new Dictionary<string, object>
                        {
                            ["NoncurrentDays"] = 7
                        }
                    },
                    new Dictionary<string, object>
                    {
                        ["Id"] = "CleanupExpiredWebhookArchiveDeleteMarkers",
                        ["Status"] = "Enabled",
                        ["ExpiredObjectDeleteMarker"] = true
                    }
                }
            }
        });

        template.HasResourceProperties("AWS::S3::BucketPolicy", new Dictionary<string, object>
        {
            ["PolicyDocument"] = Match.ObjectLike(new Dictionary<string, object>
            {
                ["Statement"] = Match.ArrayWith(new object[]
                {
                    Match.ObjectLike(new Dictionary<string, object>
                    {
                        ["Effect"] = "Deny",
                        ["Action"] = "s3:*",
                        ["Condition"] = new Dictionary<string, object>
                        {
                            ["Bool"] = new Dictionary<string, object>
                            {
                                ["aws:SecureTransport"] = "false"
                            }
                        }
                    })
                })
            })
        });

        template.HasOutput("PaymentsWebhookArchiveBucketName", new Dictionary<string, object>());
    }

    [Fact]
    public void PaymentsObservabilityStack_creates_SNS_and_core_alarms_without_RDS_instance()
    {
        var app = new App();
        var stack = new PaymentsObservabilityStack(app, "TestObservabilityStack", new PaymentsObservabilityStackProps
        {
            Environment = "prod"
        });

        var template = Template.FromStack(stack);

        template.ResourceCountIs("AWS::SNS::Topic", 1);
        template.ResourceCountIs("AWS::RDS::DBInstance", 0);
        template.ResourceCountIs("AWS::CloudWatch::Alarm", 6);
        template.HasOutput("PaymentsAlarmsTopicArn", new Dictionary<string, object>());

        // ShamCash 24h warning lag alarm
        template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["Namespace"] = PaymentsObservabilityStack.MetricsNamespace,
            ["MetricName"] = "payments.reconciliation.run.age_seconds",
            ["Threshold"] = 86400,
            ["Dimensions"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["Name"] = "provider",
                    ["Value"] = "sham-cash"
                }
            }
        });

        // Archive missing inside 90d alarm
        template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["Namespace"] = PaymentsObservabilityStack.MetricsNamespace,
            ["MetricName"] = "payments.webhook_archive.missing_active",
            ["Threshold"] = 1
        });
    }

    [Fact]
    public void PaymentsObservabilityStack_adds_RDS_health_alarms_when_context_identifier_is_supplied()
    {
        var app = new App(new AppProps
        {
            Context = new Dictionary<string, object>
            {
                ["rdsInstanceIdentifier"] = "alphazero-prod-pg"
            }
        });

        var stack = new PaymentsObservabilityStack(app, "TestObservabilityStackWithRds", new PaymentsObservabilityStackProps
        {
            Environment = "prod"
        });

        var template = Template.FromStack(stack);

        template.ResourceCountIs("AWS::RDS::DBInstance", 0);
        template.ResourceCountIs("AWS::CloudWatch::Alarm", 9);

        template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["Namespace"] = "AWS/RDS",
            ["MetricName"] = "CPUUtilization",
            ["Dimensions"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["Name"] = "DBInstanceIdentifier",
                    ["Value"] = "alphazero-prod-pg"
                }
            }
        });

        template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["Namespace"] = "AWS/RDS",
            ["MetricName"] = "FreeStorageSpace"
        });

        template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["Namespace"] = "AWS/RDS",
            ["MetricName"] = "DatabaseConnections"
        });
    }
}
