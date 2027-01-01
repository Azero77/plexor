namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;

public record IssuePlaybackTicketResult(
    string Ticket,
    Guid VideoId,
    int ExpiresInSeconds);
