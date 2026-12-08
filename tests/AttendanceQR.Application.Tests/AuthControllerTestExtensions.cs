using AttendanceQR.Api.Contracts;
using AttendanceQR.Api.Controllers;
using AttendanceQR.Application.Common;
using Microsoft.AspNetCore.Mvc;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// forgot-pin/verify takes the platform's settings from DI (<c>[FromServices] AppOptions</c>) since it
/// started refusing operator accounts. Most tests are about an ordinary employee on a company with no
/// operators, and call it the way they always did; this supplies empty settings for them. A test about
/// an operator passes its own <see cref="AppOptions"/> to the controller method directly.
/// </summary>
internal static class AuthControllerTestExtensions
{
    public static Task<IActionResult> ForgotPinVerify(this AuthController controller, ForgotPinVerifyRequest request)
        => controller.ForgotPinVerify(request, new AppOptions());
}
