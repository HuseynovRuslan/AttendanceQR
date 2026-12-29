namespace AttendanceQR.Domain.Enums;

/// <summary>
/// The document a person's prior service was read from (<see cref="Entities.EmployeeHrProfile"/>). Stored as a number;
/// never renumber one.
/// </summary>
public enum PriorServiceSource
{
    /// <summary>«Əmək kitabçası».</summary>
    WorkBook = 1,

    /// <summary>«ƏMAS çıxarışı» — the state's electronic register of employment contracts.</summary>
    Emas = 2,

    /// <summary>«Digər sənəd» — an archive certificate, an employer's letter.</summary>
    OtherDocument = 3,
}
