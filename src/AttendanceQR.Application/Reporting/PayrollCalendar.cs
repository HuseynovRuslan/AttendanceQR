namespace AttendanceQR.Application.Reporting;

/// <summary>
/// Counts what <see cref="PayrollMath"/> prices: for each calendar month a report period touches, the person's norm
/// (working days in the whole month), the norm days that were paid for (inside the period and inside the employment),
/// and the days to deduct. Pure — the caller answers «was this a working day for this person» and hands over the
/// period's day rows — so every edge (a weekend inside an unpaid leave, a hire on the 20th, a report across New Year)
/// is a unit test rather than a database.
/// </summary>
public static class PayrollCalendar
{
    /// <summary>One day of the report period, as the stored or live day row has it.</summary>
    /// <param name="Absent">«Qayıb», and not «Gözlənilir» — the only absence that costs money.</param>
    /// <param name="Unpaid">On «Ödənişsiz məzuniyyət» that day (an OnLeave day whose leave is of the Unpaid type).</param>
    /// <param name="Worked">Turned up: on time, late, or still without a check-out.</param>
    public readonly record struct Day(DateOnly Date, bool Absent, bool Unpaid, bool Worked);

    /// <param name="Months">One entry per calendar month the period touches, oldest first.</param>
    /// <param name="CalendarNormMonths">Months in which the person had no working day at all by their schedule (a
    /// flexible shift with no days ticked, a month of holidays), so calendar days were used as the norm instead.
    /// Said on the line — a rate per calendar day is a different rate.</param>
    /// <param name="WorkedOutside">Days in the period the person worked although they were outside the employment
    /// (before the hire date or after the leaving date). Not paid by this line — said on it, because either the date
    /// or the attendance is wrong, and only a person can tell which.</param>
    /// <param name="AbsentOutside">Absences outside the employment, likewise left out of the deduction.</param>
    /// <param name="PeriodNormDays">Norm days inside the period, employment aside. More than the months' PaidDays
    /// exactly when the entered hire or leaving date cut the period short — the line is paid for part of it.</param>
    public sealed record Result(
        IReadOnlyList<PayrollMath.MonthInput> Months, int CalendarNormMonths, int WorkedOutside, int AbsentOutside,
        int PeriodNormDays = 0)
    {
        /// <summary>The employment covers fewer of the period's working days than the period holds.</summary>
        public bool Prorated => Months.Sum(m => m.PaidDays) < PeriodNormDays;
    }

    /// <summary>Whether a date lies inside [hire, termination], either end open when not entered.</summary>
    public static bool Employed(DateOnly date, DateOnly? hireDate, DateOnly? terminationDate)
        => (hireDate is null || date >= hireDate.Value) && (terminationDate is null || date <= terminationDate.Value);

    /// <param name="isNormDay">Was this date one of the person's working days — their shift, rotation or plan, less
    /// holidays and granted rest days. Asked for every day of every month the period touches, including days outside
    /// it: the norm is the WHOLE month's.</param>
    /// <param name="days">The person's day rows inside [<paramref name="from"/>, <paramref name="to"/>].</param>
    public static Result Build(
        DateOnly from, DateOnly to, DateOnly? hireDate, DateOnly? terminationDate,
        Func<DateOnly, bool> isNormDay, IReadOnlyCollection<Day> days)
    {
        var months = new List<PayrollMath.MonthInput>();
        var calendarMonths = 0;
        var periodNorm = 0;
        bool InPeriod(DateOnly d) => d >= from && d <= to;
        bool Employed(DateOnly d) => PayrollCalendar.Employed(d, hireDate, terminationDate);

        for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            var last = month.AddMonths(1).AddDays(-1);
            var norm = new HashSet<DateOnly>();
            for (var d = month; d <= last; d = d.AddDays(1))
                if (isNormDay(d))
                    norm.Add(d);

            // No working day at all this month by the schedule. Without a norm there is no daily rate, and the old
            // answer — pay the whole salary and deduct nothing — would hand a full month to somebody hired on the
            // 30th. Calendar days are the one neutral norm left; the line says it was used.
            if (norm.Count == 0)
            {
                calendarMonths++;
                for (var d = month; d <= last; d = d.AddDays(1))
                    norm.Add(d);
            }

            periodNorm += norm.Count(InPeriod);
            var paid = norm.Count(d => InPeriod(d) && Employed(d));
            var inMonth = days.Where(x => x.Date >= month && x.Date <= last && InPeriod(x.Date) && Employed(x.Date)).ToList();
            months.Add(new PayrollMath.MonthInput(
                month.Year, month.Month, norm.Count, paid,
                AbsentDays: inMonth.Count(x => x.Absent),
                // DAT-002: only an unpaid day that was a WORKING day costs a day's pay. The Saturday, Sunday or bayram
                // inside a fortnight of unpaid leave was never going to be paid for — the norm does not hold it — and
                // charging it was 210 ₼ for a five-working-day leave instead of 150 ₼.
                UnpaidDays: inMonth.Count(x => x.Unpaid && norm.Contains(x.Date))));
        }

        return new Result(
            months, calendarMonths,
            WorkedOutside: days.Count(x => x.Worked && InPeriod(x.Date) && !Employed(x.Date)),
            AbsentOutside: days.Count(x => x.Absent && InPeriod(x.Date) && !Employed(x.Date)),
            PeriodNormDays: periodNorm);
    }
}
