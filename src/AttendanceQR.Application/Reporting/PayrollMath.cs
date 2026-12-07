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
/// <item><b>Daily rate</b> — salary ÷ norm: «660 ÷ 22 = 30 ₼».</item>
/// <item><b>Accrued</b> — the salary for the norm days that fall inside the report period AND inside the person's
/// employment: the whole salary for a whole month, «660 × 7 ÷ 22 = 210 ₼» for somebody employed for seven of the
/// twenty-two.</item>
/// <item><b>Deduction</b> — the daily rate for every unexcused absence and every UNPAID-leave day that was a working
/// day. Everything else — paid leave, sick leave, permission, business trips, overtime — moves no money here.</item>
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
/// </summary>
public static class PayrollMath
{
    /// <summary>One calendar month's share of a payroll line, as <see cref="PayrollCalendar"/> counts it.</summary>
    /// <param name="NormDays">The person's working days in the WHOLE month — the divisor. Never cut to the report
    /// period or to the employment: a day's pay does not depend on which dates somebody asked about.</param>
    /// <param name="PaidDays">Norm days inside the report period AND inside the employment (hire to leaving date).
    /// Equal to <paramref name="NormDays"/> for a whole month of a person employed throughout.</param>
    /// <param name="AbsentDays">Unexcused absences («Qayıb») inside the period and the employment — never
    /// «Gözlənilir», which is a shift that has not started yet.</param>
    /// <param name="UnpaidDays">Unpaid-leave days inside the period and the employment that were WORKING days. A
    /// Saturday, Sunday or bayram inside an unpaid leave was never going to be paid for, so it costs nothing (DAT-002).</param>
    public readonly record struct MonthInput(int Year, int Month, int NormDays, int PaidDays, int AbsentDays, int UnpaidDays);

    /// <summary>One month, priced. <paramref name="Payable"/> is that month's own, never below zero.</summary>
    public sealed record MonthResult(
        int Year, int Month, int NormDays, int PaidDays, int AbsentDays, int UnpaidDays,
        decimal PerDay, decimal Accrued, decimal Deduction, decimal Payable);

    /// <summary>The whole line: every month the period touches, and their sums.</summary>
    public sealed record PeriodResult(
        IReadOnlyList<MonthResult> Months, int NormDays, int PaidDays, decimal Accrued, decimal Deduction, decimal Payable)
    {
        /// <summary>
        /// The daily rate when every month the line actually used — paid for, or charged in — has the same one (always,
        /// for one month); null when they differ: a figure printed under «Günlük» must be the one that was charged. A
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
    }

    /// <summary>
    /// One month. Rounding is the accountant's convention the old code used — to the qəpik, half away from zero —
    /// applied once to each money figure:
    /// <list type="bullet">
    /// <item>the daily rate, and the deduction as rate × days (so «30 × 5 = 150» is what the sheet says and what it
    /// charges);</item>
    /// <item>the accrued salary straight from salary × days ÷ norm, NOT rate × days: a whole month is the salary itself
    /// rather than 22 × 22.73 = 500.06, and two halves of a month add back up to it (to the qəpik, except at an exact
    /// half-qəpik tie, where each half rounds up: 645.15 ₼ in two halves of 11 days is 322.58 + 322.58).</item>
    /// </list>
    /// Payable never goes below zero, and that is per month — see <see cref="ComputePeriod"/>.
    /// </summary>
    public static MonthResult ComputeMonth(decimal salary, MonthInput m)
    {
        if (m.NormDays <= 0)
            // A month with no working day in it for this person. PayrollCalendar falls back to calendar days before it
            // ever gets here, so this is a guard, not a rule: nothing is accrued and nothing is deducted.
            return new MonthResult(m.Year, m.Month, 0, 0, m.AbsentDays, m.UnpaidDays, 0m, 0m, 0m, 0m);

        var paid = Math.Clamp(m.PaidDays, 0, m.NormDays);
        var perDay = Round(salary / m.NormDays);
        var accrued = paid == m.NormDays ? salary : Round(salary * paid / m.NormDays);
        // Unexcused absence AND unpaid leave. Different facts about a person — one is a no-show, the other agreed in
        // advance — but the same cost: a working day that is not paid for.
        var deduction = Round(perDay * (m.AbsentDays + m.UnpaidDays));
        // An absence ledger must never turn into a debt the worker owes. The negative case: a rounding residue
        // (22 × 29.55 = 650.10 on a 650 ₼ salary), or more charged days than paid ones — a «Qayıb» written on a
        // Saturday, which the norm does not hold.
        var payable = Math.Max(0m, accrued - deduction);
        return new MonthResult(
            m.Year, m.Month, m.NormDays, paid, m.AbsentDays, m.UnpaidDays, perDay, accrued, deduction, payable);
    }

    /// <summary>
    /// A period of one month or several. Each month is priced on its own norm — December's daily rate is not
    /// November's — and the line is their sum.
    ///
    /// The zero floor is taken month by month, not over the period: a month whose charges outweigh what it earned pays
    /// nothing, and does not reach into another month's pay. Floored over the period, a December with five absences on
    /// four paid days (the fifth a Saturday) took 30 ₼ out of a whole November — 630 ₼ for two months that pay 660 ₼
    /// and 0 ₼ when asked about one at a time. So the line's Payable can be more than Accrued − Deduction; it is never
    /// less.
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
