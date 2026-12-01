using System.Net;

namespace AttendanceQR.Api;

/// <summary>
/// The login invitation a new company's responsible person receives — «Giriş dəvəti».
///
/// Pure, and apart from the controller, so the words a customer reads can be tested without a mail server.
/// It carries exactly what the console's «Məlumatları kopyala» card always carried — where to sign in, with
/// what, and the temporary PIN — because that is what the operator used to paste into a message by hand.
/// The PIN is temporary: the first sign-in replaces it (MustChangePin), so a forwarded copy of this mail
/// stops working the moment the person it was meant for has used it.
/// </summary>
public static class TenantInviteMail
{
    public sealed record Message(string Subject, string Html, string Text);

    public static Message Build(string companyName, string personName, string email, string tempPin, string loginUrl)
    {
        var company = string.IsNullOrWhiteSpace(companyName) ? "Şirkət" : companyName.Trim();
        var name = string.IsNullOrWhiteSpace(personName) ? null : personName.Trim();
        var url = string.IsNullOrWhiteSpace(loginUrl) ? "https://app.qrlog.az" : loginUrl.Trim();

        var subject = $"QRLog — «{company}» üçün giriş dəvəti";

        var text =
            $"{(name is null ? "Salam!" : $"Salam, {name}!")}\n\n" +
            $"«{company}» QRLog platformasına qoşuldu və siz şirkətin administratoru təyin olundunuz.\n\n" +
            $"Giriş ünvanı: {url}\n" +
            $"E-poçt: {email}\n" +
            $"Müvəqqəti PIN: {tempPin}\n\n" +
            "İlk girişdə öz PIN-inizi təyin edəcəksiniz — müvəqqəti PIN bundan sonra işləməyəcək.\n" +
            "Bu məktubu heç kimə göndərməyin.\n\n" +
            "QRLog";

        string H(string s) => WebUtility.HtmlEncode(s);

        var html = $$"""
            <!doctype html>
            <html lang="az">
            <body style="margin:0;padding:0;background:#f4f6fa;font-family:Inter,Segoe UI,Arial,sans-serif;color:#152238">
              <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f4f6fa;padding:32px 12px">
                <tr><td align="center">
                  <table role="presentation" width="560" cellpadding="0" cellspacing="0" style="max-width:560px;width:100%;background:#ffffff;border:1px solid #e1e7f0;border-radius:12px">
                    <tr><td style="padding:28px 32px 8px">
                      <div style="font-size:26px;font-weight:700;letter-spacing:-0.01em"><span style="color:#101b2d">QR</span><span style="color:#315ceb">log</span></div>
                    </td></tr>
                    <tr><td style="padding:8px 32px 0">
                      <h1 style="margin:16px 0 8px;font-size:22px;line-height:30px;font-weight:600;color:#152238">Giriş dəvəti</h1>
                      <p style="margin:0 0 6px;font-size:15px;line-height:22px;color:#152238">{{H(name is null ? "Salam!" : $"Salam, {name}!")}}</p>
                      <p style="margin:0 0 20px;font-size:15px;line-height:22px;color:#54647a">«{{H(company)}}» QRLog platformasına qoşuldu və siz şirkətin administratoru təyin olundunuz.</p>
                    </td></tr>
                    <tr><td style="padding:0 32px">
                      <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f6f8fc;border-radius:8px">
                        <tr><td style="padding:14px 18px;font-size:14px;color:#54647a;width:150px">Giriş ünvanı</td><td style="padding:14px 18px;font-size:14px;font-weight:600"><a href="{{H(url)}}" style="color:#315ceb;text-decoration:none">{{H(url)}}</a></td></tr>
                        <tr><td style="padding:14px 18px;font-size:14px;color:#54647a">E-poçt</td><td style="padding:14px 18px;font-size:14px;font-weight:600;color:#152238">{{H(email)}}</td></tr>
                        <tr><td style="padding:14px 18px;font-size:14px;color:#54647a">Müvəqqəti PIN</td><td style="padding:14px 18px;font-size:20px;font-weight:700;letter-spacing:0.2em;color:#152238;font-family:Consolas,Menlo,monospace">{{H(tempPin)}}</td></tr>
                      </table>
                    </td></tr>
                    <tr><td style="padding:20px 32px 8px">
                      <a href="{{H(url)}}" style="display:inline-block;background:#315ceb;color:#ffffff;text-decoration:none;font-size:14px;font-weight:600;padding:12px 20px;border-radius:8px">Platformaya daxil ol</a>
                    </td></tr>
                    <tr><td style="padding:12px 32px 28px">
                      <p style="margin:0;font-size:13px;line-height:19px;color:#54647a">İlk girişdə öz PIN-inizi təyin edəcəksiniz — müvəqqəti PIN bundan sonra işləməyəcək. Bu məktubu heç kimə göndərməyin.</p>
                    </td></tr>
                  </table>
                  <p style="margin:16px 0 0;font-size:12px;color:#68788e">QRLog · Davamiyyət platforması</p>
                </td></tr>
              </table>
            </body>
            </html>
            """;

        return new Message(subject, html, text);
    }
}
