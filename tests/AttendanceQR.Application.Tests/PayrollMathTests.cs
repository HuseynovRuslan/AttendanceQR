using AttendanceQR.Application.Reporting;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// The payroll arithmetic, pure. First written after the 2026-09-02 review found it taking real money wrongly
/// (business-trip days left out of the divisor); rewritten for audit DAT-002 / DAT-003 (2026-12), when the divisor
/// stopped being «the working days the report happened to contain» and became the person's norm for the whole
/// calendar month. Which days ARE norm days — weekends, holidays, shifts, rotations, the employment window — is the
/// other half, in <see cref="PayrollCalendarTests"/>.
/// </summary>
public class PayrollMathTests
{
    private static PayrollMath.MonthInput Month(
        int norm, int paid, int absent = 0, int unpaid = 0, int year = 2026, int month = 12)
        => new(year, month, norm, paid, absent, unpaid);

    [Fact]
    public void Audit_DAT_002_five_unpaid_working_days_cost_five_days_pay()
    {
        // 660 ₼, 22 working days: 30 ₼ a day. Five unpaid working days: 150 ₼. (The old code charged the seven
        // CALENDAR days of the leave, weekend included — 210 ₼; which days are working days is PayrollCalendar's half.)
        var m = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 22, unpaid: 5));

        Assert.Equal(30m, m.PerDay);
        Assert.Equal(150m, m.Deduction);
        Assert.Equal(660m, m.Accrued);
    }

    [Fact]
    public void Audit_DAT_003_seven_working_days_of_twenty_two_earn_seven_days_pay()
    {
        // 660 ₼, 22 working days in the month, employed for 7 of them: 210 ₼, not 660 ₼.
        var m = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 7));

        Assert.Equal(30m, m.PerDay);
        Assert.Equal(210m, m.Accrued);
        Assert.Equal(0m, m.Deduction);
    }

    [Fact]
    public void A_whole_month_is_the_salary_itself_not_rate_times_days()
    {
        // 500 / 22 = 22.727… → 22.73 a day, and 22 × 22.73 = 500.06. A whole month must pay the salary, not six qəpik
        // more — so the accrued figure comes from salary × days ÷ norm, never from the rounded rate.
        var m = PayrollMath.ComputeMonth(500m, Month(norm: 22, paid: 22));

        Assert.Equal(22.73m, m.PerDay);
        Assert.Equal(500m, m.Accrued);
    }

    [Fact]
    public void Two_halves_of_a_month_add_back_up_to_the_salary()
    {
        // Somebody who leaves on the 10th and somebody who takes the post from the 11th share one month's 21 working
        // days. Each half is rounded once; together they are the salary to the qəpik.
        var first = PayrollMath.ComputeMonth(500m, Month(norm: 21, paid: 10));
        var second = PayrollMath.ComputeMonth(500m, Month(norm: 21, paid: 11));

        Assert.Equal(238.10m, first.Accrued);    // 238.095…
        Assert.Equal(261.90m, second.Accrued);   // 261.904…
        Assert.Equal(500m, first.Accrued + second.Accrued);
    }

    [Fact]
    public void Leave_permission_and_trips_cost_nothing_only_absence_and_unpaid_do()
    {
        // 600 over a norm of 24: 25 a day. Two unexcused absences cost 50. Paid leave, sick leave, permission and a
        // business trip are all inside the 24 and cost nothing — nothing but absence and unpaid leave is ever priced.
        var p = PayrollMath.ComputePeriod(600m, [Month(norm: 24, paid: 24, absent: 2)]);

        Assert.Equal(25m, p.PerDay);
        Assert.Equal(50m, p.Deduction);
        Assert.Equal(550m, p.Payable);
    }

    [Fact]
    public void The_daily_rate_does_not_depend_on_the_dates_asked_about()
    {
        // DAT-003's other face. The old divisor was the report's own working days, so one absence on the 2nd, looked at
        // on the 2nd, cost half the salary (660 ÷ 2 = 330 ₼). Now the norm is the month's, whatever the period.
        var firstTwoDays = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 2, absent: 1));
        var wholeMonth = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 22, absent: 1));

        Assert.Equal(30m, firstTwoDays.Deduction);
        Assert.Equal(wholeMonth.Deduction, firstTwoDays.Deduction);
        Assert.Equal(60m, firstTwoDays.Accrued);   // what two working days earn
    }

    [Fact]
    public void Several_months_are_priced_each_on_its_own_norm_and_summed()
    {
        // 15 Nov – 15 Dec: November has 20 working days (10 inside the period), December 23 (11 inside it). The old
        // code paid ONE salary for the whole span, at one rate built from both months' days together.
        var p = PayrollMath.ComputePeriod(1000m, [
            Month(norm: 20, paid: 10, absent: 1, year: 2026, month: 11),
            Month(norm: 23, paid: 11, unpaid: 2, year: 2026, month: 12)]);

        Assert.Equal(2, p.Months.Count);
        Assert.Equal(50m, p.Months[0].PerDay);         // 1000 / 20
        Assert.Equal(43.48m, p.Months[1].PerDay);      // 1000 / 23 = 43.478…
        Assert.Equal(500m, p.Months[0].Accrued);       // 1000 × 10 / 20
        Assert.Equal(478.26m, p.Months[1].Accrued);    // 1000 × 11 / 23 = 478.260…
        Assert.Equal(978.26m, p.Accrued);
        Assert.Equal(136.96m, p.Deduction);            // 1 × 50 + 2 × 43.48
        Assert.Equal(841.30m, p.Payable);
        Assert.Null(p.PerDay);                         // two rates: no single «Günlük» to print
        Assert.Equal(43, p.NormDays);
        Assert.Equal(21, p.PaidDays);
    }

    [Fact]
    public void A_period_wholly_outside_the_employment_earns_nothing()
    {
        // Somebody hired for next month. The old code paid them their whole salary for this one.
        var m = PayrollMath.ComputeMonth(400m, Month(norm: 22, paid: 0));

        Assert.Equal(0m, m.Accrued);
        Assert.Equal(0m, m.Deduction);
    }

    [Fact]
    public void A_month_with_no_norm_prices_nothing()
    {
        // The guard: PayrollCalendar never hands over a zero norm (it falls back to calendar days), but if it did,
        // nothing is divided by zero and nothing is paid or taken.
        var m = PayrollMath.ComputeMonth(400m, Month(norm: 0, paid: 0, absent: 3));

        Assert.Equal(0m, m.PerDay);
        Assert.Equal(0m, m.Accrued);
        Assert.Equal(0m, m.Deduction);
    }

    [Fact]
    public void Paid_days_cannot_exceed_the_norm()
    {
        var m = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 30));

        Assert.Equal(22, m.PaidDays);
        Assert.Equal(660m, m.Accrued);
    }

    [Fact]
    public void Payable_never_goes_below_zero()
    {
        // The negative case comes from ROUNDING: 100 / 7 rounds up to 14.29, and seven absences deduct 7 × 14.29 =
        // 100.03 — three qəpik more than the salary. An absence ledger must never turn into a debt the worker owes.
        var p = PayrollMath.ComputePeriod(100m, [Month(norm: 7, paid: 7, absent: 7)]);

        Assert.Equal(14.29m, p.PerDay);
        Assert.Equal(100.03m, p.Deduction);
        Assert.Equal(0m, p.Payable);
    }

    [Fact]
    public void The_zero_floor_is_per_month_so_one_month_never_reaches_into_another()
    {
        // Review of the DAT-002/003 fix: somebody who left on Saturday 5 December after a whole November, absent 1–4
        // December and marked «Qayıb» on the Saturday too. December alone: 4 paid days (120 ₼) against 5 charged
        // (150 ₼) → 0. November alone: 660. Floored over the period the line said 630 — November paying for December.
        var p = PayrollMath.ComputePeriod(660m, [
            Month(norm: 21, paid: 21, year: 2026, month: 11),
            Month(norm: 22, paid: 4, absent: 5)]);

        Assert.Equal(660m, p.Months[0].Payable);
        Assert.Equal(0m, p.Months[1].Payable);
        Assert.Equal(660m, p.Payable);
        // The sums beside it are still the plain sums: what was earned and what was charged.
        Assert.Equal(780m, p.Accrued);
        Assert.Equal(150m, p.Deduction);
    }

    [Fact]
    public void A_rounding_residue_stays_in_its_own_month()
    {
        // 650 ₼ ÷ 22 = 29.55 a day; a December absent throughout charges 22 × 29.55 = 650.10. Beside a whole November
        // the line is 650.00, not 649.90.
        var p = PayrollMath.ComputePeriod(650m, [
            Month(norm: 21, paid: 21, year: 2026, month: 11),
            Month(norm: 22, paid: 22, absent: 22)]);

        Assert.Equal(650.10m, p.Months[1].Deduction);
        Assert.Equal(650m, p.Payable);
    }

    [Fact]
    public void The_daily_rate_printed_is_the_one_the_line_used()
    {
        // Hired in December, the report from 1 November: November is in the period but outside the employment — it pays
        // and charges nothing, so its rate (660 ÷ 21) was never used and December's 30 ₼ is the line's «Günlük».
        var hiredInDecember = PayrollMath.ComputePeriod(660m, [
            Month(norm: 21, paid: 0, year: 2026, month: 11),
            Month(norm: 22, paid: 7, absent: 1)]);
        Assert.Equal(30m, hiredInDecember.PerDay);

        // Both months used at different rates: no single figure.
        var both = PayrollMath.ComputePeriod(660m, [
            Month(norm: 21, paid: 21, year: 2026, month: 11),
            Month(norm: 22, paid: 7, absent: 1)]);
        Assert.Null(both.PerDay);
    }

    [Fact]
    public void Rounding_is_away_from_zero_at_the_half_qepik()
    {
        // 500 / 3 = 166.666… → 166.67; 1 / 8 = 0.125 → 0.13 (banker's rounding would give 0.12). The accountant's
        // convention the old code used, kept.
        Assert.Equal(166.67m, PayrollMath.ComputeMonth(500m, Month(norm: 3, paid: 3)).PerDay);
        Assert.Equal(0.13m, PayrollMath.ComputeMonth(1m, Month(norm: 8, paid: 8)).PerDay);
    }

    [Fact]
    public void The_deduction_is_the_printed_rate_times_the_days()
    {
        // What the sheet says is what it charges: 3 × 22.73 = 68.19, not 3 × 22.7272… = 68.18.
        var m = PayrollMath.ComputeMonth(500m, Month(norm: 22, paid: 22, absent: 3));

        Assert.Equal(22.73m, m.PerDay);
        Assert.Equal(68.19m, m.Deduction);
    }
}
