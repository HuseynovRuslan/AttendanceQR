namespace AttendanceQR.Application.Reporting;

/// <summary>
/// Counts what <see cref="PayrollMath"/> prices: for each calendar month a report period touches, the person's norm
/// (working days in the whole month), the norm days that were paid for (inside the period, inside the employment, and
/// up to today), the days to deduct, and — when the period runs past today — the days a forecast assumes. Pure — the
/// caller answers «was this a working day for this person» and hands over the day rows — so every edge (a weekend
/// inside an unpaid leave, a hire on the 20th, a report across New Year, a month half over) is a unit test rather than
/// a database.
/// </summary>
public static class PayrollCalendar
{
    /// <summary>One day, as the stored or live day row has it.</summary>
    /// <param name="Absent">«Qayıb», and not «Gözlənilir» — the only absence that costs money.</param>
    /// <param name="Unpaid">On «Ödənişsiz məzuniyyət» that day (an OnLeave day whose leave is of the Unpaid type).</param>
    /// <param name="Worked">Turned up: on time, late, or still without a check-out.</param>
    /// <param name="DayOff">Recorded as a day off («İstirahət» / «Həftəsonu» / «Bayram») — the day as it was judged when
    /// it was written, by the schedule in force then.</param>
    public readonly record struct Day(DateOnly Date, bool Absent, bool Unpaid, bool Worked, bool DayOff = false);

    /// <param name="Months">One entry per calendar month the period touches, oldest first.</param>
    /// <param name="CalendarNormMonths">Months in which the person had no working day at all by their schedule (a
    /// flexible shift with no days ticked, a month of holidays), so calendar days were used as the norm instead.
    /// Said on the line — a rate per calendar day is a different rate.</param>
    /// <param name="WorkedOutside">Days in the period the person worked although they were outside the employment
    /// (before the hire date or after the leaving date). Not paid by this line — said on it, because either the date
    /// or the attendance is wrong, and only a person can tell which.</param>
    /// <param name="AbsentOutside">Absences outside the employment, likewise left out of the deduction.</param>
    /// <param name="PeriodNormDays">Norm days inside the period, employment aside — today's and the forecast's alike.
    /// More than the months' paid and forecast days together exactly when the entered hire or leaving date cut the
    /// period short — the line is paid for part of it.</param>
    /// <param name="AbsentOffNorm">Charged absences on days that are not norm days — a «Qayıb yaz» on a day off, or a
    /// day judged by a schedule that has changed since. Charged as before; said on the line.</param>
    /// <param name="DayOffOnNorm">Days recorded as a day off that the schedule, as it is configured NOW, calls working
    /// days: the branch's week, the person's rotation or their shift changed after the day was written. The norm is
    /// built from today's settings (only a shift's own edits and the plan keep their history), so such a line may be
    /// priced on a norm the tabel does not show.</param>
    /// <param name="UnpaidWithoutDays">Norm days up to today inside the period and the employment covered by an unpaid
    /// leave but with no day row at all — an account that was switched off, say. Not charged: the money is read from
    /// the day rows. (Days still to come are the forecast's, which does count them.)</param>
    /// <param name="MissingDayRows">Norm days up to today inside the period and the employment with no day row at
    /// all, and neither an unpaid leave (above) nor an account still being set up (no row is written for those, on
    /// purpose) to explain it: a switched-off account, a person whose days were written under another branch than
    /// the one asked about, a night the job did not run. They are PAID — the norm counts them — and nothing is charged
    /// for them, while the tabel prints such a day as «Q» from the calendar. Said on the line.</param>
    public sealed record Result(
        IReadOnlyList<PayrollMath.MonthInput> Months, int CalendarNormMonths, int WorkedOutside, int AbsentOutside,
        int PeriodNormDays = 0, int AbsentOffNorm = 0, int DayOffOnNorm = 0, int UnpaidWithoutDays = 0,
        int MissingDayRows = 0)
    {
        /// <summary>The employment covers fewer of the period's working days than the period holds.</summary>
        public bool Prorated => Months.Sum(m => m.PaidDays + m.ForecastPaidDays) < PeriodNormDays;

        /// <summary>Some month of the period runs past today: the line has a forecast beside its own figures.</summary>
        public bool HasForecast => Months.Any(m => m.Forecast);
    }

    /// <summary>Whether a date lies inside [hire, termination], either end open when not entered.</summary>
    public static bool Employed(DateOnly date, DateOnly? hireDate, DateOnly? terminationDate)
        => (hireDate is null || date >= hireDate.Value) && (terminationDate is null || date <= terminationDate.Value);

    /// <param name="isNormDay">Was this date one of the person's working days — their shift, rotation or plan, less
    /// holidays and granted rest days. Asked for every day of every month the period touches, including days outside
    /// it: the norm is the WHOLE month's.</param>
    /// <param name="days">The person's day rows from the 1st of <paramref name="from"/>'s month up to
    /// <paramref name="to"/>. The rows before <paramref name="from"/> are only the running count the rounding is taken
    /// on (<see cref="PayrollMath.MonthInput.ChargedBefore"/>) — nothing in them is charged on this line.</param>
    /// <param name="unpaidLeaveOn">Whether an unpaid leave on record covers the date — asked only for norm days that
    /// have no row: to say so on the line (<see cref="Result.UnpaidWithoutDays"/>) for a day that has passed, and to
    /// forecast it as not paid for a day still to come. Never charged from here.</param>
    /// <param name="today">The company's today. Days after it have not happened: they are neither paid nor charged,
    /// only forecast. Null: every day counts as passed (a pure calendar question).</param>
    /// <param name="onboardingOn">Whether the account was still being set up on the date (AttendanceCalculator
    /// .IsStillOnboarding) — the nightly job writes no row for such a day on purpose, so its missing row is not
    /// worth a note.</param>
    public static Result Build(
        DateOnly from, DateOnly to, DateOnly? hireDate, DateOnly? terminationDate,
        Func<DateOnly, bool> isNormDay, IReadOnlyCollection<Day> days, Func<DateOnly, bool>? unpaidLeaveOn = null,
        DateOnly? today = null, Func<DateOnly, bool>? onboardingOn = null)
    {
        var months = new List<PayrollMath.MonthInput>();
        var calendarMonths = 0;
        var periodNorm = 0;
        var absentOffNorm = 0;
        var dayOffOnNorm = 0;
        var unpaidWithoutDays = 0;
        var missingDayRows = 0;
        var workedOutside = 0;
        var absentOutside = 0;
        // One row per day: a duplicate must not count twice.
        var rows = new Dictionary<DateOnly, Day>();
        foreach (var d in days)
            rows.TryAdd(d.Date, d);
        bool Happened(DateOnly d) => today is null || d <= today.Value;
        bool Employed(DateOnly d) => PayrollCalendar.Employed(d, hireDate, terminationDate);
        bool UnpaidLeave(DateOnly d) => unpaidLeaveOn?.Invoke(d) == true;

        for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            var last = month.AddMonths(1).AddDays(-1);
            var scheduled = new HashSet<DateOnly>();
            for (var d = month; d <= last; d = d.AddDays(1))
                if (isNormDay(d))
                    scheduled.Add(d);
            var norm = scheduled;

            // No working day at all this month by the schedule. Without a norm there is no daily rate, and the old
            // answer — pay the whole salary and deduct nothing — would hand a full month to somebody hired on the
            // 30th. Calendar days are the one neutral norm left; the line says it was used.
            if (scheduled.Count == 0)
            {
                calendarMonths++;
                norm = new HashSet<DateOnly>();
                for (var d = month; d <= last; d = d.AddDays(1))
                    norm.Add(d);
            }

            int paidBefore = 0, chargedBefore = 0, paid = 0, absent = 0, unpaid = 0, forecastPaid = 0, forecastUnpaid = 0;
            var forecast = false;
            for (var d = month; d <= last && d <= to; d = d.AddDays(1))
            {
                var isNorm = norm.Contains(d);
                var employed = Employed(d);
                var hasRow = rows.TryGetValue(d, out var row);

                if (d < from)
                {
                    // Before the period, in its first month: only the running count the rounding is taken on — what
                    // the same person's line for the 1st up to here paid and charged (its forecast, for days to come).
                    if (isNorm && employed) paidBefore++;
                    if (Happened(d)
                            ? hasRow && employed && (row.Absent || (row.Unpaid && isNorm))
                            : isNorm && employed && UnpaidLeave(d))
                        chargedBefore++;
                    continue;
                }

                if (isNorm) periodNorm++;

                if (!Happened(d))
                {
                    // Still to come: no row, nothing paid or charged — only the forecast, beside the figures.
                    forecast = true;
                    if (isNorm && employed)
                    {
                        forecastPaid++;
                        if (UnpaidLeave(d)) forecastUnpaid++;
                    }
                    continue;
                }

                if (!employed)
                {
                    if (hasRow && row.Worked) workedOutside++;
                    if (hasRow && row.Absent) absentOutside++;
                    continue;
                }

                if (isNorm) paid++;
                if (hasRow)
                {
                    // Every absence inside the employment, as before — including one written on a day off, which the
                    // owner has not ruled on (counted, so the line says so).
                    if (row.Absent) absent++;
                    if (row.Absent && !isNorm) absentOffNorm++;
                    // DAT-002: only an unpaid day that was a WORKING day costs a day's pay. The Saturday, Sunday or
                    // bayram inside a fortnight of unpaid leave was never going to be paid for — the norm does not hold
                    // it — and charging it was 210 ₼ for a five-working-day leave instead of 150 ₼.
                    if (row.Unpaid && isNorm) unpaid++;
                    // Against the schedule itself, not the calendar fallback: in a month with no scheduled day every
                    // day off is what the schedule says, and the line already says the norm was calendar days.
                    if (row.DayOff && scheduled.Contains(d)) dayOffOnNorm++;
                }
                else if (isNorm)
                {
                    if (UnpaidLeave(d)) unpaidWithoutDays++;
                    else if (onboardingOn?.Invoke(d) != true) missingDayRows++;
                }
            }

            months.Add(new PayrollMath.MonthInput(
                month.Year, month.Month, norm.Count, paid, absent, unpaid,
                PaidBefore: paidBefore, ChargedBefore: chargedBefore,
                Forecast: forecast, ForecastPaidDays: forecastPaid, ForecastUnpaidDays: forecastUnpaid));
        }

        return new Result(
            months, calendarMonths,
            WorkedOutside: workedOutside,
            AbsentOutside: absentOutside,
            PeriodNormDays: periodNorm,
            AbsentOffNorm: absentOffNorm,
            DayOffOnNorm: dayOffOnNorm,
            UnpaidWithoutDays: unpaidWithoutDays,
            MissingDayRows: missingDayRows);
    }
}
