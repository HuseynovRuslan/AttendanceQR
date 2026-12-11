namespace AttendanceQR.Application.Reporting;

/// <summary>
/// The per-employee payroll arithmetic, kept a pure function so it can be tested — the first review of it
/// (2026-09-02) found live money being taken wrongly, and so did the second (audit DAT-002/DAT-003, 2026-12).
///
/// The model: a fixed monthly salary is earned day by day over the working days of each CALENDAR MONTH.
/// <list type="bullet">
/// <item><b>Norm</b> — the person's own scheduled working days in the whole month (their shift, rotation or plan,
/// less the company's holidays and their granted rest days): «Ayda 22 iş günü». Built by
/// <see cref="PayrollCalendar"/>.</item>
/// <item><b>Accrued</b> — the salary for the norm days that fall inside the report period AND inside the person's
/// employment AND have already happened: the whole salary for a whole month, «660 × 7 ÷ 22 = 210 ₼» for somebody
/// employed for seven of the twenty-two.</item>
/// <item><b>Deduction</b> — the salary for every unexcused absence and every UNPAID-leave day that was a working
/// day: «660 × 5 ÷ 22 = 150 ₼». Everything else — paid leave, sick leave, permission, business trips, overtime —
/// moves no money here.</item>
/// <item><b>Forecast</b> — only when the period runs past today, and only beside the figures above, never in them:
/// what the line comes to if every remaining norm day is paid, less the unpaid leave already on record for them.</item>
/// </list>
///
/// What it replaced divided the salary by the working days the REPORT happened to contain and paid the whole salary
/// for them. Two audit findings were that one rule:
/// <list type="bullet">
/// <item>DAT-003 — somebody who joined or left mid-month had seven days in the month and the whole salary spread over
/// those seven: 660 ₼ for seven days' work instead of 210 ₼. The same rule docked 660 ÷ 2 = 330 ₼ for one absence on
/// the 3rd of a month, and the whole salary for one absence in a one-day report.</item>
/// <item>DAT-002 — the deduction counted unpaid leave in CALENDAR days while the divisor counted working days, so a
/// Monday-to-Sunday unpaid week cost seven days' pay (210 ₼) for five working days (150 ₼).</item>
/// </list>
///
/// <b>Rounding</b> (to the qəpik, half away from zero — the accountant's convention the old code used). Every money
/// figure is salary × days ÷ norm, rounded ONCE, on a running count of the month's days from the 1st: a stretch of a
/// month is «the amount up to its last day» less «the amount up to the day before it». So
/// <list type="bullet">
/// <item>a whole month is the salary itself, and an all-absent month charges exactly the salary;</item>
/// <item>what the pieces of a month — two halves, today's figure and the forecast's remaining days — ACCRUE adds back
/// up to the month to the qəpik, and so, nearly always, does what they charge and pay. Not always: a piece whose every
/// paid day is charged pays exactly nothing (its charge is capped at what it accrued), and that cap can leave the
/// pieces a qəpik off the month — 645.15 ₼ absent from the 10th of December is 205.27 for the month, 205.28 + 0.00 in
/// halves; and a charged «Qayıb» on a day off (decision list Q-1) can push a piece's charge past what it accrued, by a
/// day's pay. No rounding of a running count can have every piece add up, never pay below zero and keep the month
/// at salary × days ÷ norm all at once (the independent review, 2026-12). The month's own figure is the one to pay
/// by; the trade-off is the owner's decision Q-6;</item>
/// <item>the daily rate is printed for information only. The first version charged rate × days, and the rate is
/// itself rounded: 650 ÷ 22 = 29.55, and 22 × 29.55 = 650.10 — a 650 ₼ month absent throughout charged ten qəpik
/// more than it earned (and a 640 ₼ one paid 0.02 ₼ for nothing). Two halves of 645.15 ₼ each rounded up to 322.58.</item>
/// </list>
/// </summary>
public static class PayrollMath
{
    /// <summary>One calendar month's share of a payroll line, as <see cref="PayrollCalendar"/> counts it.</summary>
    /// <param name="NormDays">The person's working days in the WHOLE month — the divisor. Never cut to the report
    /// period or to the employment: a day's pay does not depend on which dates somebody asked about.</param>
    /// <param name="PaidDays">Norm days inside the report period AND inside the employment (hire to leaving date),
    /// up to today. Equal to <paramref name="NormDays"/> for a whole, finished month of a person employed throughout.</param>
    /// <param name="AbsentDays">Unexcused absences («Qayıb») inside the period and the employment — never
    /// «Gözlənilir», which is a shift that has not started yet.</param>
    /// <param name="UnpaidDays">Unpaid-leave days inside the period and the employment that were WORKING days. A
    /// Saturday, Sunday or bayram inside an unpaid leave was never going to be paid for, so it costs nothing (DAT-002).</param>
    /// <param name="PaidBefore">Paid days of this month BEFORE the period starts (the 1st up to the day before) — only
    /// the running count the rounding is taken on. Zero when the period starts on the 1st.</param>
    /// <param name="ChargedBefore">Likewise, charged days (absences + unpaid working days) of this month before the
    /// period starts.</param>
    /// <param name="Forecast">The period runs past today in this month: <paramref name="ForecastPaidDays"/> and
    /// <paramref name="ForecastUnpaidDays"/> are priced into a forecast, kept apart from the figures above.</param>
    /// <param name="ForecastPaidDays">Norm days after today, inside the period and the employment.</param>
    /// <param name="ForecastUnpaidDays">Of those, the ones an unpaid leave on record already covers.</param>
    /// <param name="UnpaidHourShare">Unpaid HOURLY leave («ödənişsiz saatlıq icazə») inside the period and the employment,
    /// as a share of days — each day measured against its own shift (HourlyLeaveShare). Charged like unpaid leave days
    /// and never in the norm: the day it fell on is already counted there as the working day it was. Zero without the
    /// hourly-leave module.</param>
    public readonly record struct MonthInput(
        int Year, int Month, int NormDays, int PaidDays, int AbsentDays, int UnpaidDays,
        int PaidBefore = 0, int ChargedBefore = 0,
        bool Forecast = false, int ForecastPaidDays = 0, int ForecastUnpaidDays = 0,
        decimal UnpaidHourShare = 0m);

    /// <summary>One month, priced. <paramref name="Payable"/> is that month's own: Accrued − Deduction, never below
    /// zero. <paramref name="PerDay"/> is salary ÷ norm, for reading only — see the class remarks.</summary>
    /// <param name="Forecast">Null unless the month runs past today.</param>
    public sealed record MonthResult(
        int Year, int Month, int NormDays, int PaidDays, int AbsentDays, int UnpaidDays,
        decimal PerDay, decimal Accrued, decimal Deduction, decimal Payable, MonthForecast? Forecast = null);

    /// <summary>The month's part of the period as it stands if every remaining norm day is paid. The money figures are
    /// the WHOLE month-part (today's figures plus the remaining days), not the remainder alone.</summary>
    /// <param name="RemainingDays">Norm days after today inside the period and the employment — the assumption.</param>
    /// <param name="RemainingUnpaidDays">Of those, days an unpaid leave on record covers: forecast as not paid.</param>
    public sealed record MonthForecast(
        int RemainingDays, int RemainingUnpaidDays, decimal Accrued, decimal Deduction, decimal Payable);

    /// <summary>The whole line: every month the period touches, and their sums.</summary>
    public sealed record PeriodResult(
        IReadOnlyList<MonthResult> Months, int NormDays, int PaidDays, decimal Accrued, decimal Deduction, decimal Payable)
    {
        /// <summary>
        /// The daily rate when every month the line actually used — paid for, or charged in — has the same one (always,
        /// for one month); null when they differ: one figure under «Günlük» must not pretend to be every month's. A
        /// month of the period outside the employment pays and charges nothing, so its rate does not count.
        /// </summary>
        public decimal? PerDay
        {
            get
            {
                var used = Months.Where(m => m.PaidDays > 0 || m.AbsentDays + m.UnpaidDays > 0).ToList();
                var rates = (used.Count > 0 ? used : Months).Select(m => m.PerDay).Distinct().ToList();
                return rates.Count == 1 ? rates[0] : null;
            }
        }

        /// <summary>
        /// The line as it stands if every remaining norm day is paid — null when no month of the period runs past
        /// today. A month already over counts at its own figures; a month still running at its forecast.
        /// </summary>
        public PeriodForecast? Forecast => Months.Any(m => m.Forecast is not null)
            ? new PeriodForecast(
                Months.Sum(m => m.Forecast?.RemainingDays ?? 0),
                Months.Sum(m => m.Forecast?.RemainingUnpaidDays ?? 0),
                Months.Sum(m => m.Forecast?.Accrued ?? m.Accrued),
                Months.Sum(m => m.Forecast?.Deduction ?? m.Deduction),
                Months.Sum(m => m.Forecast?.Payable ?? m.Payable))
            : null;
    }

    /// <summary>The forecast of a whole line: see <see cref="PeriodResult.Forecast"/>.</summary>
    public sealed record PeriodForecast(
        int RemainingDays, int RemainingUnpaidDays, decimal Accrued, decimal Deduction, decimal Payable);

    /// <summary>
    /// One month. Accrued and Deduction are each salary × days ÷ norm on the month's running count (see the class
    /// remarks), and Payable is the one less the other.
    ///
    /// The deduction never exceeds what the month earned — a month charged more than it paid pays nothing, and does
    /// not turn into a debt. That happens with a «Qayıb» written on a Saturday, which the norm does not hold (four paid
    /// days, five charged); and on a stretch in which every paid day was charged, which pays nothing even where the
    /// running count would leave a stray qəpik.
    /// </summary>
    public static MonthResult ComputeMonth(decimal salary, MonthInput m)
    {
        if (m.NormDays <= 0)
            // A month with no working day in it for this person. PayrollCalendar falls back to calendar days before it
            // ever gets here, so this is a guard, not a rule: nothing is accrued and nothing is deducted.
            return new MonthResult(m.Year, m.Month, 0, 0, m.AbsentDays, m.UnpaidDays, 0m, 0m, 0m, 0m,
                m.Forecast ? new MonthForecast(0, 0, 0m, 0m, 0m) : null);

        var norm = m.NormDays;
        // The salary for the first k days of the month's norm. The whole norm is the salary itself, whatever the
        // rounding would make of it; past it (charged days beyond the norm — absences on days off) the same rate runs on.
        decimal UpTo(decimal k) => k == norm ? salary : Round(salary * k / norm);

        var before = Math.Clamp(m.PaidBefore, 0, norm);
        var paid = Math.Clamp(m.PaidDays, 0, norm - before);
        var chargedBefore = Math.Max(0, m.ChargedBefore);
        // Unexcused absence AND unpaid leave. Different facts about a person — one is a no-show, the other agreed in
        // advance — but the same cost: a working day that is not paid for. Unpaid hourly leave is the same cost for the
        // part of a day it took (the opt-in modules' rule, kept through DAT-002/003).
        var charged = Math.Max(0, m.AbsentDays) + Math.Max(0, m.UnpaidDays) + Math.Max(0m, m.UnpaidHourShare);

        var (accrued, deduction) = Price(before, paid, chargedBefore, charged);

        MonthForecast? forecast = null;
        if (m.Forecast)
        {
            var remaining = Math.Clamp(m.ForecastPaidDays, 0, norm - before - paid);
            var remainingUnpaid = Math.Clamp(m.ForecastUnpaidDays, 0, remaining);
            var (fAccrued, fDeduction) = Price(before, paid + remaining, chargedBefore, charged + remainingUnpaid);
            forecast = new MonthForecast(remaining, remainingUnpaid, fAccrued, fDeduction, fAccrued - fDeduction);
        }

        return new MonthResult(
            m.Year, m.Month, norm, paid, m.AbsentDays, m.UnpaidDays,
            Round(salary / norm), accrued, deduction, accrued - deduction, forecast);

        (decimal Accrued, decimal Deduction) Price(int paidBefore, int paidDays, int chargedBeforeDays, decimal chargedDays)
        {
            var a = UpTo(paidBefore + paidDays) - UpTo(paidBefore);
            var d = chargedDays >= paidDays
                ? a
                : Math.Min(a, UpTo(chargedBeforeDays + chargedDays) - UpTo(chargedBeforeDays));
            return (a, d);
        }
    }

    /// <summary>
    /// A period of one month or several. Each month is priced on its own norm — December's daily rate is not
    /// November's — and the line is their sum.
    ///
    /// The zero floor is month by month, not over the period: a month whose charges outweigh what it earned pays
    /// nothing, and does not reach into another month's pay. Floored over the period, a December with five absences on
    /// four paid days (the fifth a Saturday) took 30 ₼ out of a whole November — 630 ₼ for two months that pay 660 ₼
    /// and 0 ₼ when asked about one at a time. Because the floor is taken by capping each month's deduction at its
    /// accrual, the line still reads Accrued − Deduction = Payable.
    /// </summary>
    public static PeriodResult ComputePeriod(decimal salary, IReadOnlyList<MonthInput> months)
    {
        var priced = months.Select(m => ComputeMonth(salary, m)).ToList();
        return new PeriodResult(
            priced, priced.Sum(m => m.NormDays), priced.Sum(m => m.PaidDays),
            priced.Sum(m => m.Accrued), priced.Sum(m => m.Deduction), priced.Sum(m => m.Payable));
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
