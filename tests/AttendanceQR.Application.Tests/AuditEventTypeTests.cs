using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// An audit event's number is what AuditLogs keeps. C# lets two names share a number without a word, and a merge that
/// keeps both sides of a clash — two branches that each took «the next free one» — does exactly that: one event's rows
/// would then read as the other's on every screen that filters by type. One number, one name.
/// </summary>
public class AuditEventTypeTests
{
    [Fact]
    public void Every_audit_event_number_belongs_to_one_name()
    {
        var clashes = Enum.GetNames<AuditEventType>()
            .GroupBy(name => (int)Enum.Parse<AuditEventType>(name))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g)}")
            .ToList();

        Assert.Empty(clashes);
    }
}
