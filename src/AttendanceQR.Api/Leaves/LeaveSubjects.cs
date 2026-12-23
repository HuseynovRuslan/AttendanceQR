using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AttendanceQR.Api.Leaves;

/// <summary>
/// Who a desk may file a leave for — the one part of filing the two desks do NOT share. The admin desk reaches anyone in
/// the company; the manager desk reaches whom <c>ManagerController.LeaveSubjectAsync</c> says, in Legacy, Shadow and
/// Enforced alike. <see cref="LeaveRecordOperations.CreateAsync"/> asks in a fixed order: <see cref="PrecheckAsync"/>
/// once, before anything else is read; then <see cref="ResolveAsync"/> per person, after the note is checked.
/// </summary>
public interface ILeaveSubjects
{
    /// <summary>What a person this desk may not file for is skipped as.</summary>
    LeaveSkipReason NotFiled { get; }

    /// <summary>Once per batch. False refuses the whole request as <see cref="LeaveCreateError.EmployeeNotFound"/>.</summary>
    Task<bool> PrecheckAsync(IReadOnlyList<Guid> ids, CancellationToken ct);

    /// <summary>The person's name when this desk may file for them; null when it may not.</summary>
    Task<string?> ResolveAsync(Guid id, CancellationToken ct);
}

/// <summary>
/// The admin desk: anyone in the company — the tenant filter is the boundary. Everybody named is looked up in one read;
/// when none of them exists the request is refused outright, and a batch with some unknown ids skips just those.
/// </summary>
public sealed class CompanyLeaveSubjects(AppDbContext db) : ILeaveSubjects
{
    private Dictionary<Guid, string> _people = [];

    public LeaveSkipReason NotFiled => LeaveSkipReason.EmployeeNotFound;

    public async Task<bool> PrecheckAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        _people = await db.Employees
            .Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, e.FullName })
            .ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        return _people.Count > 0;
    }

    public Task<string?> ResolveAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_people.TryGetValue(id, out var fullName) ? fullName : null);
}

/// <summary>
/// The manager desk: each person goes through the desk's own gate (<paramref name="gate"/> — the controller's
/// <c>LeaveSubjectAsync</c>, which also records or applies the permission model's answer), one at a time, as a single
/// leave always has: filing for several people at once must not become a way around it. Nothing is read up front.
/// </summary>
public sealed class ManagedLeaveSubjects(Func<Guid, Task<Employee?>> gate) : ILeaveSubjects
{
    public LeaveSkipReason NotFiled => LeaveSkipReason.EmployeeNotManaged;

    public Task<bool> PrecheckAsync(IReadOnlyList<Guid> ids, CancellationToken ct) => Task.FromResult(true);

    public async Task<string?> ResolveAsync(Guid id, CancellationToken ct) => (await gate(id))?.FullName;
}
