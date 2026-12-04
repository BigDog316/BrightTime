using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Localisation;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Hosting.Mail;

/// <summary>
/// The account emails' shape: paragraphs, one link as a button, a footer. Shared by the request
/// hosts' account mail and the provisioning tool's invitations (D172).
/// </summary>
public static class LinkEmail
{
    /// <summary>A paragraph, and its language when it isn't the email's.</summary>
    public readonly record struct Paragraph(string Text, Locale? Language = null);

    /// <summary>The email, in <paramref name="t"/>'s language, every value encoded.</summary>
    public static EmailMessage Compose(string to, string subject, Text t, IReadOnlyList<Paragraph> paragraphs, string link, string button, string footer)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(paragraphs);
        string text = string.Join("\n\n", [.. paragraphs.Select(p => p.Text), link, footer]);

        // The direction set for Arabic, since mail clients do not guess. A paragraph in another
        // language than the email's says which.
        Locale locale = t.Locale;
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             {string.Concat(paragraphs.Select(Html))}<p><a href="{WebUtility.HtmlEncode(link)}">{WebUtility.HtmlEncode(button)}</a></p>
             <p>{WebUtility.HtmlEncode(footer)}</p>
             </div>
             """;

        return new EmailMessage(to, subject, html, text, locale);

        string Html(Paragraph p) => p.Language is { } language && language != locale
            ? $"<p lang=\"{language.Code}\" dir=\"{language.Direction}\">{WebUtility.HtmlEncode(p.Text)}</p>\n"
            : $"<p>{WebUtility.HtmlEncode(p.Text)}</p>\n";
    }
}
