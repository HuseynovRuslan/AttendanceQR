using AttendanceQR.Api;
using AttendanceQR.Api.Contracts;
using AttendanceQR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AttendanceQR.Application.Tests.Postgres;

/// <summary>The answer on face comparison over the real schema: the migration's columns, and the profile the app reads
/// the answer from (which the in-memory store cannot run).</summary>
public class FaceConsentPgTests
{
    [PgFact]
    public async Task The_profile_tells_the_app_the_answer_and_only_that_persons()
    {
        await using var rig = await PgScanRig.CreateAsync();
        async Task<(object?, object?)> ProfileAsync(Guid who)
        {
            await using var db = rig.Db();
            var me = await rig.Controller(db, DateTime.UtcNow, who).MyProfile();
            return (PgScanRig.Field(me, "faceConsent"), PgScanRig.Field(me, "faceConsentText"));
        }

        Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));   // nobody is asked by the migration

        foreach (var (agree, word) in new[] { (true, "agreed"), (false, "refused"), (true, "agreed") })
        {
            await using var db = rig.Db();
            await rig.Controller(db, DateTime.UtcNow).AnswerFaceConsent(new FaceConsentRequest(agree, FaceConsent.CurrentText));
            Assert.Equal((word, FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));
            Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.OtherEmployeeId));
        }

        // Their agreement to an earlier text: the app is told to ask again.
        await using (var db = rig.Db())
            await db.Employees.Where(e => e.Id == rig.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.FaceConsentTextVersion, FaceConsent.CurrentText - 1));
        Assert.Equal(("none", FaceConsent.CurrentText), await ProfileAsync(rig.EmployeeId));

        await using var check = rig.Db();
        Assert.Equal(3, await check.AuditLogs.CountAsync(a => a.EventType == AuditEventType.FaceConsentAnswered && a.EmployeeId == rig.EmployeeId));
    }
}
