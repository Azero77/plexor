using System.Net;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.IntegrationEvents;

namespace AlphaZero.Modules.Notifications;

public static class NotificationTemplates
{
    public static NotificationMessage BuildAssessmentGraded(
        AssessmentGradingCompletedIntegrationEvent evt,
        string recipientEmail,
        TenantBranding branding)
    {
        var outcome = evt.IsSuccess ? "Passed" : "Not Passed";
        var subject = $"{branding.Name}: Your quiz has been graded ({outcome})";
        var textBody =
            $"Your quiz submission has been graded at {branding.Name}.\n" +
            $"Score: {evt.Score}\n" +
            $"Result: {outcome}\n" +
            $"Submission ID: {evt.SubmissionId}";

        var bodyHtml =
            $"<p>Your quiz submission has been graded at <strong>{Encode(branding.Name)}</strong>.</p>" +
            $"<p><strong>Score:</strong> {Encode(evt.Score.ToString("0.##"))}<br/>" +
            $"<strong>Result:</strong> {Encode(outcome)}</p>";

        return new NotificationMessage(
            EventId: evt.EventId,
            TenantId: evt.TenantId,
            RecipientEmail: recipientEmail,
            Subject: subject,
            HtmlBody: WrapHtml(branding, "Quiz Graded", bodyHtml),
            TextBody: textBody,
            Branding: branding,
            EventType: nameof(AssessmentGradingCompletedIntegrationEvent));
    }

    public static NotificationMessage BuildCourseApproved(
        CourseApprovedIntegrationEvent evt,
        string recipientEmail,
        TenantBranding branding)
    {
        var subject = $"{branding.Name}: Course approved — {evt.CourseTitle}";
        var textBody =
            $"Your course \"{evt.CourseTitle}\" has been approved at {branding.Name}.";

        var bodyHtml =
            $"<p>Your course <strong>{Encode(evt.CourseTitle)}</strong> has been approved at <strong>{Encode(branding.Name)}</strong>.</p>";

        return new NotificationMessage(
            EventId: evt.EventId,
            TenantId: evt.TenantId,
            RecipientEmail: recipientEmail,
            Subject: subject,
            HtmlBody: WrapHtml(branding, "Course Approved", bodyHtml),
            TextBody: textBody,
            Branding: branding,
            EventType: nameof(CourseApprovedIntegrationEvent));
    }

    public static NotificationMessage BuildCourseRejected(
        CourseRejectedIntegrationEvent evt,
        string recipientEmail,
        TenantBranding branding)
    {
        var subject = $"{branding.Name}: Course rejected — {evt.CourseTitle}";
        var textBody =
            $"Your course \"{evt.CourseTitle}\" was rejected at {branding.Name}.\n" +
            $"Reason: {evt.RejectionReason}";

        var bodyHtml =
            $"<p>Your course <strong>{Encode(evt.CourseTitle)}</strong> was rejected at <strong>{Encode(branding.Name)}</strong>.</p>" +
            $"<p><strong>Reason:</strong> {Encode(evt.RejectionReason)}</p>";

        return new NotificationMessage(
            EventId: evt.EventId,
            TenantId: evt.TenantId,
            RecipientEmail: recipientEmail,
            Subject: subject,
            HtmlBody: WrapHtml(branding, "Course Rejected", bodyHtml),
            TextBody: textBody,
            Branding: branding,
            EventType: nameof(CourseRejectedIntegrationEvent));
    }

    private static string WrapHtml(TenantBranding branding, string heading, string contentHtml)
    {
        var color = Encode(string.IsNullOrWhiteSpace(branding.PrimaryColor)
            ? TenantBranding.PlatformDefault.PrimaryColor
            : branding.PrimaryColor);
        var logoHtml = string.IsNullOrWhiteSpace(branding.LogoUrl)
            ? string.Empty
            : $"<img src=\"{Encode(branding.LogoUrl)}\" alt=\"{Encode(branding.Name)}\" style=\"max-height:40px;margin-bottom:12px;\" /><br/>";

        return $"<div style=\"font-family:sans-serif;max-width:600px;margin:0 auto;border-top:4px solid {color};padding:24px;\">" +
               $"{logoHtml}" +
               $"<h2 style=\"color:{color};margin-top:0;\">{Encode(heading)}</h2>" +
               $"{contentHtml}" +
               $"<hr style=\"border:none;border-top:1px solid #e5e7eb;margin:24px 0;\" />" +
               $"<p style=\"font-size:12px;color:#6b7280;\">{Encode(branding.Name)}</p>" +
               "</div>";
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
