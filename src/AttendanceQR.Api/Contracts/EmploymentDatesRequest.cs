namespace AttendanceQR.Api.Contracts;

/// <summary>
/// The person's employment window, as the payroll reads it (audit DAT-003). Both are entered by a person and set
/// together, on their own endpoint — never through <c>EmployeeUpdateRequest</c>, which null-defaults every field it
/// is not handed and would blank a date on every ordinary edit. Null means «not entered»; an empty end is an open
/// employment. Neither is ever inferred from the account's activation or its being switched off.
/// </summary>
/// <param name="HireDate">First day of work («İşə qəbul tarixi»), inclusive.</param>
/// <param name="TerminationDate">Last day of work («İşdən çıxma tarixi»), inclusive.</param>
public record EmploymentDatesRequest(DateOnly? HireDate, DateOnly? TerminationDate);
