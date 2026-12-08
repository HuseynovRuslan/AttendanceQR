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
    public void An_all_absent_month_charges_exactly_its_salary()
    {
        // Round 2 of the fix (qəpik errors). The first version charged rate × days, and the rate is itself rounded:
        // 100 / 7 = 14.29, seven absences 7 × 14.29 = 100.03 — three qəpik more than the month earned. Now the deduction
        // is salary × days ÷ norm, rounded once: exactly the salary.
        var p = PayrollMath.ComputePeriod(100m, [Month(norm: 7, paid: 7, absent: 7)]);

        Assert.Equal(14.29m, p.PerDay);        // printed for information
        Assert.Equal(100m, p.Deduction);
        Assert.Equal(0m, p.Payable);

        // …and the other way: 640 / 22 = 29.09, and 22 × 29.09 = 639.98 paid a month absent throughout 0.02 ₼.
        var q = PayrollMath.ComputePeriod(640m, [Month(norm: 22, paid: 22, absent: 22)]);
        Assert.Equal(640m, q.Deduction);
        Assert.Equal(0m, q.Payable);
    }

    [Fact]
    public void Payable_never_goes_below_zero_and_the_deduction_never_exceeds_the_accrual()
    {
        // A «Qayıb» written on a Saturday: four paid days (120 ₼) against five charged. The month pays nothing; it does
        // not turn into a debt — and the deduction shown is what was actually withheld, so the line still reads
        // Accrued − Deduction = Payable.
        var m = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 4, absent: 5));

        Assert.Equal(120m, m.Accrued);
        Assert.Equal(120m, m.Deduction);
        Assert.Equal(0m, m.Payable);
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
        // December's deduction is capped at what December earned, so the sums beside it still subtract to the payable.
        Assert.Equal(780m, p.Accrued);
        Assert.Equal(120m, p.Deduction);
        Assert.Equal(p.Accrued - p.Deduction, p.Payable);
    }

    [Fact]
    public void A_month_absent_throughout_does_not_reach_into_another()
    {
        // 650 ₼: a December absent throughout charges exactly 650 (it used to be 22 × 29.55 = 650.10, a residue the
        // per-month floor had to swallow). Beside a whole November the line is 650.
        var p = PayrollMath.ComputePeriod(650m, [
            Month(norm: 21, paid: 21, year: 2026, month: 11),
            Month(norm: 22, paid: 22, absent: 22)]);

        Assert.Equal(650m, p.Months[1].Deduction);
        Assert.Equal(0m, p.Months[1].Payable);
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
    public void The_deduction_is_rounded_once_not_rate_times_days()
    {
        // 500 / 22 = 22.7272… → 22.73 a day. Three absences: 500 × 3 ÷ 22 = 68.1818… → 68.18. The first version charged
        // 3 × 22.73 = 68.19, and across a month that error grows by up to half a qəpik a day (22 × 29.55 = 650.10 on a
        // 650 ₼ salary). «Günlük» is printed for reading; the money is the salary's share, rounded once.
        var m = PayrollMath.ComputeMonth(500m, Month(norm: 22, paid: 22, absent: 3));

        Assert.Equal(22.73m, m.PerDay);
        Assert.Equal(68.18m, m.Deduction);
        Assert.Equal(431.82m, m.Payable);
    }

    // ─── Round 2 (2026-12): a running count from the 1st, and the forecast kept apart. ───────────────────────────

    [Fact]
    public void Two_halves_of_a_month_add_back_up_to_the_salary_even_at_a_half_qepik_tie()
    {
        // 645.15 ₼ over 22 days: eleven days are 322.575 — a tie. Each half rounded on its own came to 322.58 + 322.58
        // = 645.16. On the month's running count the second half is «the month» less «the first half»: 322.57.
        var first = PayrollMath.ComputeMonth(645.15m, Month(norm: 22, paid: 11));
        var second = PayrollMath.ComputeMonth(645.15m, Month(norm: 22, paid: 11) with { PaidBefore = 11 });

        Assert.Equal(322.58m, first.Accrued);
        Assert.Equal(322.57m, second.Accrued);
        Assert.Equal(645.15m, first.Accrued + second.Accrued);
    }

    [Fact]
    public void Deductions_in_two_halves_add_up_to_the_months()
    {
        // 650 ₼ over 22 days; one absence in each half. The month charges 650 × 2 ÷ 22 = 59.09 — not 2 × 29.55 = 59.10.
        var month = PayrollMath.ComputeMonth(650m, Month(norm: 22, paid: 22, absent: 2));
        var first = PayrollMath.ComputeMonth(650m, Month(norm: 22, paid: 11, absent: 1));
        var second = PayrollMath.ComputeMonth(650m, Month(norm: 22, paid: 11, absent: 1) with { PaidBefore = 11, ChargedBefore = 1 });

        Assert.Equal(59.09m, month.Deduction);
        Assert.Equal(month.Deduction, first.Deduction + second.Deduction);
        Assert.Equal(month.Payable, first.Payable + second.Payable);
    }

    [Fact]
    public void A_stretch_in_which_every_paid_day_was_charged_pays_nothing()
    {
        // 650 ₼ over 22: worked the 1st, absent the 2nd, and the report is for the 3rd — absent too. On the running
        // count the 3rd earns 29.55 while one more charged day is 29.54; the stretch still pays nothing, not 0.01 ₼.
        var m = PayrollMath.ComputeMonth(650m, Month(norm: 22, paid: 1, absent: 1) with { PaidBefore = 2, ChargedBefore = 1 });

        Assert.Equal(29.55m, m.Accrued);
        Assert.Equal(29.55m, m.Deduction);
        Assert.Equal(0m, m.Payable);
    }

    [Fact]
    public void Without_a_forecast_nothing_is_forecast()
    {
        var p = PayrollMath.ComputePeriod(660m, [Month(norm: 22, paid: 22)]);

        Assert.Null(p.Months[0].Forecast);
        Assert.Null(p.Forecast);
    }

    [Fact]
    public void The_forecast_sits_beside_the_months_figures_and_never_in_them()
    {
        // 660 ₼, 22 working days; on 8 December six have passed (one of them absent) and sixteen are to come, two of
        // them covered by an unpaid leave already on record. Earned so far: 6 days = 180 ₼, less one absence = 150 ₼.
        // The forecast: the whole month (660) less three charged days (one absence, two unpaid) = 570 ₼.
        var m = PayrollMath.ComputeMonth(660m, Month(norm: 22, paid: 6, absent: 1) with
        {
            Forecast = true, ForecastPaidDays = 16, ForecastUnpaidDays = 2,
        });

        Assert.Equal(180m, m.Accrued);
        Assert.Equal(30m, m.Deduction);
        Assert.Equal(150m, m.Payable);
        Assert.NotNull(m.Forecast);
        Assert.Equal(16, m.Forecast!.RemainingDays);
        Assert.Equal(2, m.Forecast.RemainingUnpaidDays);
        Assert.Equal(660m, m.Forecast.Accrued);
        Assert.Equal(90m, m.Forecast.Deduction);
        Assert.Equal(570m, m.Forecast.Payable);
    }

    [Fact]
    public void Today_and_the_remaining_days_add_up_to_the_month_to_the_qepik()
    {
        // 650 ₼ over 22: six days so far are 177.27; the whole month is 650 — so the remaining sixteen are 472.73, and
        // nothing is lost or made between the month-to-date figure and the forecast.
        var m = PayrollMath.ComputeMonth(650m, Month(norm: 22, paid: 6) with { Forecast = true, ForecastPaidDays = 16 });

        Assert.Equal(177.27m, m.Accrued);
        Assert.Equal(650m, m.Forecast!.Accrued);
        Assert.Equal(650m, m.Forecast.Payable);
    }

    [Fact]
    public void A_period_forecast_counts_a_finished_month_at_its_own_figures()
    {
        // 16 November – 15 December, asked on 8 December: November is over (its own figures), December runs on.
        var p = PayrollMath.ComputePeriod(1000m, [
            Month(norm: 20, paid: 10, absent: 1, year: 2026, month: 11),
            Month(norm: 23, paid: 5, year: 2026, month: 12) with { Forecast = true, ForecastPaidDays = 6 }]);

        Assert.Equal(500m + 217.39m, p.Accrued);      // 1000 × 10 ÷ 20 + 1000 × 5 ÷ 23
        Assert.NotNull(p.Forecast);
        Assert.Equal(6, p.Forecast!.RemainingDays);
        Assert.Equal(500m + 478.26m, p.Forecast.Accrued);   // + 1000 × 11 ÷ 23
        Assert.Equal(50m, p.Forecast.Deduction);
        Assert.Equal(928.26m, p.Forecast.Payable);
    }
}
