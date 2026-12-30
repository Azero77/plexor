namespace AlphaZero.Modules.Courses.Presentation.Courses.Items;

public record IssuePlaybackTicketResponse(string Ticket, Guid VideoId, int ExpiresInSeconds);
