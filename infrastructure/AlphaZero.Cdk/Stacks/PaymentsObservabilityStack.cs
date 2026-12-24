using Amazon.CDK;
using Amazon.CDK.AWS.CloudWatch;
using Amazon.CDK.AWS.CloudWatch.Actions;
using Amazon.CDK.AWS.SNS;
using Constructs;

namespace AlphaZero.Cdk.Stacks;

public sealed class PaymentsObservabilityStackProps : StackProps
{
    public string Environment { get; set; } = "dev";
    public string? RdsInstanceIdentifier { get; set; }
}

/// <summary>
/// Synth-only observability stack for AlphaZero Payments (Slice 5).
/// Provisions an SNS alarms topic, CloudWatch alarms mapped to AlphaZero.Payments OTel metrics,
/// and optional RDS health alarms when <c>rdsInstanceIdentifier</c> CDK context is provided.
/// Never creates a new RDS DBInstance.
/// </summary>
public sealed class PaymentsObservabilityStack : Stack
{
    public const string MetricsNamespace = "AlphaZero/Payments";
    public const double ShamCashWatermarkWarningLagSeconds = 24 * 60 * 60; // 24h warning lag

    public ITopic AlarmsTopic { get; }
    public Alarm ReconcilerFailuresAlarm { get; }
    public Alarm CriticalBalanceDriftAlarm { get; }
    public Alarm CriticalUnappliedCaptureDisputeAlarm { get; }
    public Alarm ShamCashWatermarkLagWarningAlarm { get; }
    public Alarm ArchiveMissingActiveWindowAlarm { get; }
    public Alarm StuckWebhookBacklogAlarm { get; }
    public Alarm? RdsCpuHighAlarm { get; }
    public Alarm? RdsFreeStorageLowAlarm { get; }
    public Alarm? RdsConnectionsHighAlarm { get; }

    public PaymentsObservabilityStack(
        Construct scope,
        string id,
        PaymentsObservabilityStackProps? props = null) : base(scope, id, props)
    {
        var env = props?.Environment ?? "dev";

        AlarmsTopic = new Topic(this, "PaymentsAlarmsTopic", new TopicProps
        {
            TopicName = $"alphazero-payments-alarms-{env}",
            DisplayName = $"AlphaZero Payments Alarms ({env})"
        });

        var snsAction = new SnsAction(AlarmsTopic);

        ReconcilerFailuresAlarm = CreatePaymentsAlarm(
            "ReconcilerFailuresAlarm",
            $"alphazero-payments-reconciler-failures-{env}",
            "Triggers when any Payments reconciliation run fails.",
            "payments.reconciliation.run.failures",
            Stats.SUM,
            Duration.Minutes(5),
            1,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction);

        CriticalBalanceDriftAlarm = CreatePaymentsAlarm(
            "CriticalBalanceDriftAlarm",
            $"alphazero-payments-critical-balance-drift-{env}",
            "Triggers on any Critical BalanceDrift reconciliation finding.",
            "payments.reconciliation.critical_findings",
            Stats.SUM,
            Duration.Minutes(5),
            1,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction,
            dimensions: new Dictionary<string, string> { ["kind"] = "BalanceDrift" });

        CriticalUnappliedCaptureDisputeAlarm = CreatePaymentsAlarm(
            "CriticalUnappliedCaptureDisputeAlarm",
            $"alphazero-payments-critical-unapplied-capture-dispute-{env}",
            "Triggers on any Critical UnappliedCaptureDispute reconciliation finding.",
            "payments.reconciliation.critical_findings",
            Stats.SUM,
            Duration.Minutes(5),
            1,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction,
            dimensions: new Dictionary<string, string> { ["kind"] = "UnappliedCaptureDispute" });

        ShamCashWatermarkLagWarningAlarm = CreatePaymentsAlarm(
            "ShamCashWatermarkLagWarningAlarm",
            $"alphazero-payments-shamcash-watermark-lag-24h-{env}",
            "Warning alarm: ShamCash daily reconciliation watermark age exceeded 24 hours (full settlement block at 48h).",
            "payments.reconciliation.run.age_seconds",
            Stats.MAXIMUM,
            Duration.Minutes(15),
            ShamCashWatermarkWarningLagSeconds,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction,
            dimensions: new Dictionary<string, string> { ["provider"] = "sham-cash" });

        ArchiveMissingActiveWindowAlarm = CreatePaymentsAlarm(
            "ArchiveMissingActiveWindowAlarm",
            $"alphazero-payments-archive-missing-active-{env}",
            "Triggers if an archived webhook object returns NoSuchKey inside the active 90-day retention window.",
            "payments.webhook_archive.missing_active",
            Stats.SUM,
            Duration.Minutes(5),
            1,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction);

        StuckWebhookBacklogAlarm = CreatePaymentsAlarm(
            "StuckWebhookBacklogAlarm",
            $"alphazero-payments-stuck-webhook-backlog-{env}",
            "Triggers when the webhook sweeper re-drives an elevated backlog of stuck events.",
            "payments.webhooks.stuck_redriven",
            Stats.SUM,
            Duration.Minutes(15),
            10,
            ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            evaluationPeriods: 1,
            snsAction);

        var rdsInstanceId = props?.RdsInstanceIdentifier;
        if (string.IsNullOrWhiteSpace(rdsInstanceId)
            && Node.TryGetContext("rdsInstanceIdentifier") is string ctxRdsId
            && !string.IsNullOrWhiteSpace(ctxRdsId))
        {
            rdsInstanceId = ctxRdsId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(rdsInstanceId))
        {
            var rdsDimensions = new Dictionary<string, string> { ["DBInstanceIdentifier"] = rdsInstanceId };

            RdsCpuHighAlarm = new Alarm(this, "RdsCpuHighAlarm", new AlarmProps
            {
                AlarmName = $"alphazero-payments-rds-cpu-high-{env}",
                AlarmDescription = $"RDS CPU utilization >= 80% for {rdsInstanceId}.",
                Metric = new Metric(new MetricProps
                {
                    Namespace = "AWS/RDS",
                    MetricName = "CPUUtilization",
                    Statistic = Stats.AVERAGE,
                    Period = Duration.Minutes(5),
                    DimensionsMap = rdsDimensions
                }),
                Threshold = 80,
                EvaluationPeriods = 3,
                ComparisonOperator = ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
                TreatMissingData = TreatMissingData.NOT_BREACHING
            });
            RdsCpuHighAlarm.AddAlarmAction(snsAction);

            RdsFreeStorageLowAlarm = new Alarm(this, "RdsFreeStorageLowAlarm", new AlarmProps
            {
                AlarmName = $"alphazero-payments-rds-free-storage-low-{env}",
                AlarmDescription = $"RDS free storage space <= 10 GiB for {rdsInstanceId}.",
                Metric = new Metric(new MetricProps
                {
                    Namespace = "AWS/RDS",
                    MetricName = "FreeStorageSpace",
                    Statistic = Stats.MINIMUM,
                    Period = Duration.Minutes(5),
                    DimensionsMap = rdsDimensions
                }),
                Threshold = 10d * 1024 * 1024 * 1024,
                EvaluationPeriods = 2,
                ComparisonOperator = ComparisonOperator.LESS_THAN_OR_EQUAL_TO_THRESHOLD,
                TreatMissingData = TreatMissingData.NOT_BREACHING
            });
            RdsFreeStorageLowAlarm.AddAlarmAction(snsAction);

            RdsConnectionsHighAlarm = new Alarm(this, "RdsConnectionsHighAlarm", new AlarmProps
            {
                AlarmName = $"alphazero-payments-rds-connections-high-{env}",
                AlarmDescription = $"RDS database connections >= 80 for {rdsInstanceId}.",
                Metric = new Metric(new MetricProps
                {
                    Namespace = "AWS/RDS",
                    MetricName = "DatabaseConnections",
                    Statistic = Stats.AVERAGE,
                    Period = Duration.Minutes(5),
                    DimensionsMap = rdsDimensions
                }),
                Threshold = 80,
                EvaluationPeriods = 2,
                ComparisonOperator = ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
                TreatMissingData = TreatMissingData.NOT_BREACHING
            });
            RdsConnectionsHighAlarm.AddAlarmAction(snsAction);
        }

        new CfnOutput(this, "PaymentsAlarmsTopicArn", new CfnOutputProps
        {
            Value = AlarmsTopic.TopicArn
        });
    }

    private Alarm CreatePaymentsAlarm(
        string id,
        string alarmName,
        string description,
        string metricName,
        string statistic,
        Duration period,
        double threshold,
        ComparisonOperator comparisonOperator,
        int evaluationPeriods,
        SnsAction snsAction,
        IDictionary<string, string>? dimensions = null)
    {
        var alarm = new Alarm(this, id, new AlarmProps
        {
            AlarmName = alarmName,
            AlarmDescription = description,
            Metric = new Metric(new MetricProps
            {
                Namespace = MetricsNamespace,
                MetricName = metricName,
                Statistic = statistic,
                Period = period,
                DimensionsMap = dimensions
            }),
            Threshold = threshold,
            EvaluationPeriods = evaluationPeriods,
            ComparisonOperator = comparisonOperator,
            TreatMissingData = TreatMissingData.NOT_BREACHING
        });
        alarm.AddAlarmAction(snsAction);
        return alarm;
    }
}
