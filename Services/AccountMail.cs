using System.Net;
using System.Net.Mail;

namespace DashLane.Services;

public sealed class AccountMail(IConfiguration configuration)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(configuration["Mail:Host"]) &&
        MembershipService.IsValidEmail(configuration["Mail:From"] ?? "");

    public async Task SendAsync(string recipient, string subject, string body, CancellationToken ct)
    {
        using var client = new SmtpClient(configuration["Mail:Host"]!,
            configuration.GetValue("Mail:Port", 587))
        {
            EnableSsl = true,
            Timeout = 15000
        };
        if (configuration["Mail:Username"] is { Length: > 0 } username)
            client.Credentials = new NetworkCredential(username, configuration["Mail:Password"]);

        using var message = new MailMessage(configuration["Mail:From"]!, recipient, subject, body);
        await client.SendMailAsync(message, ct);
    }
}
