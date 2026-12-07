using System.Net;
using System.Net.Mail;

namespace TaraQuiz.Services;

/// <summary>
/// Sends emails through your SMTP account (uses the built-in System.Net.Mail).
/// Settings come from appsettings.json (Email:Host, Email:Port, Email:User, Email:From, Email:FromName)
/// and the password comes from user-secrets (Email:Password).
/// Use port 587 (this is the normal one for Gmail).
/// If Email:Host is empty, nothing is sent. In Development the link is written in the Output window instead.
/// </summary>
public sealed class EmailSender
{
    private readonly IConfiguration _config;
    private readonly ILogger<EmailSender> _log;
    private readonly IHostEnvironment _env;

    public EmailSender(IConfiguration config, ILogger<EmailSender> log, IHostEnvironment env)
    {
        _config = config;
        _log = log;
        _env = env;
    }

    public async Task<bool> SendAsync(string toEmail, string subject, string htmlBody, string? devLink = null)
    {
        var host = _config["Email:Host"];

        if (string.IsNullOrWhiteSpace(host))
        {
            if (_env.IsDevelopment())
                _log.LogWarning("Email is not set up yet, so nothing was sent. Open this link instead: {Link}", devLink ?? "(none)");
            else
                _log.LogWarning("Email is not set up (Email:Host is empty). No email was sent to {To}.", toEmail);
            return false;
        }

        try
        {
            var user = _config["Email:User"];
            var password = _config["Email:Password"];
            var from = _config["Email:From"] ?? user ?? "no-reply@taraquiz.local";
            var fromName = _config["Email:FromName"] ?? "TaraQuiz";
            var port = int.TryParse(_config["Email:Port"], out var p) ? p : 587;

            using var message = new MailMessage
            {
                From = new MailAddress(from, fromName),
                Subject = subject,
                Body = htmlBody,
                IsBodyHtml = true
            };
            message.To.Add(new MailAddress(toEmail));

            using var client = new SmtpClient(host, port)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15000
            };

            if (!string.IsNullOrWhiteSpace(user))
                client.Credentials = new NetworkCredential(user, password ?? "");

            await client.SendMailAsync(message);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not send the email to {To}.", toEmail);
            return false;
        }
    }
}