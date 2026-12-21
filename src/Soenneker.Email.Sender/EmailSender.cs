using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Dtos.Email;
using Soenneker.Email.Mime.Abstract;
using Soenneker.Email.Senders.Abstract;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Dictionaries.StringString;
using Soenneker.Extensions.Dtos.Email;
using Soenneker.Extensions.Enumerable.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Messages.Email;
using Soenneker.Utils.Json;
using Soenneker.Utils.Template.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Email.Sender;

/// <inheritdoc cref="IEmailSender" />
public sealed class EmailSender : IEmailSender
{
    private static readonly Action<ILogger, string, int, Exception?> _logBuilding =
        LoggerMessage.Define<string, int>(LogLevel.Information, default, "Building and sending email (Subject: {Subject}) to {RecipientCount} recipient(s)",
            new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, string, Exception?> _logSending =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "Sending MIME message (Subject: {Subject}) to {ToList}",
            new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, int, Exception?> _logSent =
        LoggerMessage.Define<string, int>(LogLevel.Information, default, "Email (Subject: {Subject}) successfully sent to {RecipientCount} recipient(s)",
            new LogDefineOptions { SkipEnabledCheck = true });

    private readonly bool _enabled;
    private readonly bool _smtpEnabled;
    private readonly ILogger<EmailSender> _logger;
    private readonly IMimeUtil _mimeUtil;
    private readonly ITemplateUtil _templateUtil;

    private const string _defaultTemplate = "default.html";

    private readonly string _defaultAddress;
    private readonly string _defaultName;

    // Cache common roots (avoids repeated Path.Combine chains + repeated BaseDirectory lookups)
    private static readonly string _resourcesRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "LocalResources", "Email"));
    private static readonly string _templatesRoot = Path.Combine(_resourcesRoot, "Templates") + Path.DirectorySeparatorChar;
    private static readonly string _contentsRoot = Path.Combine(_resourcesRoot, "Contents") + Path.DirectorySeparatorChar;
    private static readonly string _defaultTemplatePath = Path.Combine(_templatesRoot, _defaultTemplate);

    public EmailSender(IConfiguration configuration, ILogger<EmailSender> logger, IMimeUtil mimeUtil, ITemplateUtil templateUtil)
    {
        _logger = logger;
        _mimeUtil = mimeUtil;
        _templateUtil = templateUtil;

        _enabled = bool.Parse(configuration.GetStringStrict("Email:Enabled"));
        _smtpEnabled = bool.Parse(configuration.GetStringStrict("Smtp:Enable"));
        _defaultAddress = configuration.GetStringStrict("Email:DefaultAddress");
        _defaultName = configuration.GetStringStrict("Email:DefaultName");
    }

    public async Task<bool> Send(string messageContent, string type, CancellationToken cancellationToken = default)
    {
        if (!_enabled || !_smtpEnabled)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("{Name} or SMTP is disabled by config", nameof(EmailSender));
            return false;
        }

        var msgModel = JsonUtil.Deserialize<EmailMessage>(messageContent, LibraryJsonContext.Get<EmailMessage>());

        if (msgModel is null)
            throw new InvalidOperationException($"Service bus message was not a {nameof(EmailMessage)}");

        return await Send(msgModel, cancellationToken)
            .NoSync();
    }

    public async Task<bool> Send(EmailMessage message, CancellationToken cancellationToken = default)
    {
        if (!_enabled || !_smtpEnabled)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("{Name} or SMTP is disabled by config", nameof(EmailSender));
            return false;
        }

        ArgumentNullException.ThrowIfNull(message);

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logBuilding(_logger, message.Subject, message.To.Count, null);
        }

        EmailDto emailDto;
        try
        {
            emailDto = await BuildEmailDto(message, cancellationToken)
                .NoSync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build EmailDto for message (Subject: {Subject})", message.Subject);
            throw;
        }

        try
        {
            var mimeMessage = emailDto.ToMimeMessage(_logger);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string toList = emailDto.To.ToCommaSeparatedString(true);
                _logSending(_logger, emailDto.Subject, toList, null);
            }

            await _mimeUtil.Send(mimeMessage, cancellationToken)
                           .NoSync();

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logSent(_logger, emailDto.Subject, emailDto.To.Count, null);
            }
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                _logger.LogError(ex, "SMTP send failed for message (Subject: {Subject}) to {RecipientCount} recipient(s)", emailDto.Subject, emailDto.To.Count);
            }
            else
            {
                _logger.LogError(ex, "SMTP send failed for message (Subject: {Subject})", emailDto.Subject);
            }

            throw;
        }

        return true;
    }

    private async ValueTask<EmailDto> BuildEmailDto(EmailMessage message, CancellationToken cancellationToken)
    {
        message.TemplateFileName ??= _defaultTemplate;
        message.Name ??= _defaultName;
        message.Address ??= _defaultAddress;

        string templateFilePath = message.TemplateFileName == _defaultTemplate
            ? _defaultTemplatePath
            : ResolveResourceFile(_templatesRoot, message.TemplateFileName, "template");

        // Only build content path when needed
        string? contentFilePath = message.ContentFileName is null ? null : ResolveResourceFile(_contentsRoot, message.ContentFileName, "content");

        // Avoid allocating an empty dictionary twice; pre-size a bit since we add "subject".
        Dictionary<string, object> tokens;
        if (message.Tokens is null)
        {
            tokens = new Dictionary<string, object>(capacity: 1);
        }
        else
        {
            tokens = message.Tokens.ToObjectDictionary();

            // If ToObjectDictionary might create a tight dictionary, adding capacity here is usually not worth it,
            // but if you control it, consider over-allocating by +1 when constructing inside that method.
        }

        // Use indexer to overwrite rather than throw if already present (safer + avoids exception path)
        tokens["subject"] = message.Subject;

        string renderedBody = contentFilePath is not null
            ? await _templateUtil.RenderWithContent(templateFilePath, tokens, contentFilePath, "bodyText", message.Partials, cancellationToken)
                                 .NoSync()
            : await _templateUtil.Render(templateFilePath, tokens, message.Partials, cancellationToken)
                                 .NoSync();

        return new EmailDto
        {
            Body = renderedBody,
            Subject = message.Subject,
            Name = message.Name,
            Address = message.Address,
            ReplyTo = message.ReplyTo,
            To = message.To,
            Cc = message.Cc,
            Bcc = message.Bcc,
            Format = message.Format,
            Priority = message.Priority
        };
    }

    private static string ResolveResourceFile(string fullRoot, string relativePath, string description)
    {
        string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));

        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The email {description} file must be located under {fullRoot}");

        return fullPath;
    }
}
