using System.Net;
using System.Text.RegularExpressions;

namespace AttendanceQR.Api.Ops;

/// <summary>The commands of ops mode.</summary>
internal enum OpsCommand
{
    /// <summary>Name and role of an operator — what the break-glass script shows before it asks for confirmation.</summary>
    OperatorShow,

    /// <summary>B1.1: a one-time «keçid kodu» for a locked-out operator, sent to the owner's Telegram.</summary>
    OperatorUnlock,

    /// <summary>B1.1 review R-11: end every session of an operator (and take back their unused code).</summary>
    OperatorRevokeSessions,
}

/// <summary>Process exit codes of ops mode. The break-glass script passes them on.</summary>
internal static class OpsExit
{
    public const int Ok = 0;
    public const int Failed = 1;     // something broke: the database, the configuration
    public const int Usage = 2;      // the arguments or the reason on stdin
    public const int Refused = 3;    // switched off, not an operator, a limit, Telegram not configured
    public const int NotSent = 4;    // a code was made but could not be delivered — and was revoked
}

/// <summary>
/// The arguments of <c>dotnet AttendanceQR.Api.dll ops …</c>, read strictly (B1.1 review, R-13): a known command, each
/// known option at most once and each with a value of the expected shape, nothing else. Anything unknown, repeated,
/// missing or malformed refuses the whole command — there is no «ignored». The reason is never an argument: it is read
/// from stdin, so it is not in the process list and cannot smuggle options in.
///
/// <c>--by</c> and <c>--from</c> are what the script says about who ran it (SUDO_USER and the SSH client's address).
/// They are recorded as claims: whoever holds root can run the command with other values.
/// </summary>
internal sealed record OpsArguments(OpsCommand Command, Guid EmployeeId, string By, string From)
{
    public const string UsageText =
        "usage:\n" +
        "  dotnet AttendanceQR.Api.dll ops operator-show --employee <id>\n" +
        "  dotnet AttendanceQR.Api.dll ops operator-unlock --employee <id> --by <user> --from <ip|local>    (reason on stdin)\n" +
        "  dotnet AttendanceQR.Api.dll ops operator-revoke-sessions --employee <id> --by <user> --from <ip|local>    (reason on stdin)";

    // A Linux account name, as sudo reports it.
    private static readonly Regex UserName = new("^[A-Za-z_][A-Za-z0-9_.-]{0,31}$", RegexOptions.CultureInvariant);

    // An address as SSH_CONNECTION writes it: digits, hex, dots and colons only (no zone, no brackets, no port).
    private static readonly Regex AddressChars = new("^[0-9A-Fa-f:.]{2,45}$", RegexOptions.CultureInvariant);

    public static bool TryParse(string[] args, out OpsArguments? parsed, out string error)
    {
        parsed = null;
        if (args.Length < 2 || args[0] != "ops")
        {
            error = "no command";
            return false;
        }

        OpsCommand command;
        string[] allowed;
        switch (args[1])
        {
            case "operator-show":
                command = OpsCommand.OperatorShow;
                allowed = ["--employee"];
                break;
            case "operator-unlock":
                command = OpsCommand.OperatorUnlock;
                allowed = ["--employee", "--by", "--from"];
                break;
            case "operator-revoke-sessions":
                command = OpsCommand.OperatorRevokeSessions;
                allowed = ["--employee", "--by", "--from"];
                break;
            default:
                error = "unknown command";
                return false;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i += 2)
        {
            var option = args[i];
            if (!allowed.Contains(option, StringComparer.Ordinal))
            {
                error = $"unknown or misplaced argument #{i}";
                return false;
            }
            if (values.ContainsKey(option))
            {
                error = $"{option} given twice";
                return false;
            }
            if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
            {
                error = $"{option} needs a value";
                return false;
            }
            values[option] = args[i + 1];
        }
        foreach (var option in allowed)
            if (!values.ContainsKey(option))
            {
                error = $"{option} is required";
                return false;
            }

        if (!Guid.TryParseExact(values["--employee"], "D", out var employeeId) || employeeId == Guid.Empty)
        {
            error = "--employee must be an employee id (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)";
            return false;
        }

        var by = "-";
        var from = "-";
        if (command != OpsCommand.OperatorShow)
        {
            by = values["--by"];
            if (!UserName.IsMatch(by))
            {
                error = "--by must be a server account name";
                return false;
            }
            from = values["--from"];
            if (from != "local" && !(AddressChars.IsMatch(from) && IPAddress.TryParse(from, out _)))
            {
                error = "--from must be an IP address or «local»";
                return false;
            }
        }

        parsed = new OpsArguments(command, employeeId, by, from);
        error = string.Empty;
        return true;
    }
}
