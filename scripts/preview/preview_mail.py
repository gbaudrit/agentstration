"""Optional private retrieval links; SMTP stays in trusted CI, never in the guest or Runtime."""
from contextlib import contextmanager
from email.message import EmailMessage
from email.utils import formataddr, formatdate, make_msgid
import re
import smtplib
import ssl

import azure_credentials
import preview

SETTINGS = ('PREVIEW_EMAIL_ENABLED', 'PREVIEW_SMTP_HOST', 'PREVIEW_SMTP_PORT', 'PREVIEW_SMTP_TLS',
            'PREVIEW_SMTP_FROM', 'PREVIEW_SMTP_USERNAME', 'PREVIEW_SMTP_PASSWORD', 'PREVIEW_EMAIL_RECIPIENTS')
DELIVERIES = {'email', 'email-submitted', 'email-failed'}


@contextmanager
def isolated_settings(environment):
    """Provider subprocesses must not inherit mail credentials or recipient addresses."""
    values = {key: environment.pop(key) for key in SETTINGS if key in environment}
    try:
        yield values
    finally:
        environment.update(values)


def enabled(settings):
    # An invalid opt-in still withholds the public link instead of falling back.
    return settings.get('PREVIEW_EMAIL_ENABLED', '').lower() not in ('', 'false')


def address(value):
    preview.require(isinstance(value, str) and len(value) <= 254
                    and re.fullmatch(r'[A-Za-z0-9.!#$%&\'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?\.[A-Za-z]{2,63}', value),
                    'Invalid protected preview email address; value withheld.')
    return value


def configuration(settings):
    preview.require(settings.get('PREVIEW_EMAIL_ENABLED', '').lower() == 'true', 'Invalid preview email activation.')
    host = settings.get('PREVIEW_SMTP_HOST', '')
    preview.require(len(host) <= 253 and re.fullmatch(r'[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?', host),
                    'Invalid protected SMTP host; value withheld.')
    port = settings.get('PREVIEW_SMTP_PORT', '')
    preview.require(isinstance(port, str) and port.isascii() and port.isdigit() and 1 <= int(port) <= 65535,
                    'Invalid protected SMTP port.')
    mode = settings.get('PREVIEW_SMTP_TLS', '')
    preview.require(mode in ('ssl', 'starttls'), 'Preview SMTP requires verified TLS.')
    sender = address(settings.get('PREVIEW_SMTP_FROM', ''))
    recipients = settings.get('PREVIEW_EMAIL_RECIPIENTS', '')
    preview.require(len(recipients) <= 2600 and '\r' not in recipients and '\n' not in recipients,
                    'Invalid protected recipient list; values withheld.')
    recipients = [address(value.strip()) for value in recipients.split(',')]
    preview.require(1 <= len(recipients) <= 10 and len(set(recipients)) == len(recipients),
                    'Invalid protected recipient list; values withheld.')
    username, password = (settings.get(key, '') for key in ('PREVIEW_SMTP_USERNAME', 'PREVIEW_SMTP_PASSWORD'))
    preview.require(0 < len(username) <= 254 and 0 < len(password) <= 4096
                    and not any(char in username + password for char in '\r\n\x00'),
                    'Missing or invalid SMTP credentials; values withheld.')
    return host, int(port), mode, sender, recipients, username, password


def send(settings, result, credential):
    host, port, mode, sender, recipients, username, password = configuration(settings)
    message = EmailMessage()
    message['From'] = formataddr(('Agentstration', sender))
    # Bcc recipients stay in the SMTP envelope, not in each recipient's message.
    message['To'] = sender
    message['Subject'] = 'Agentstration preview access: ' + result['environmentId']
    message['Date'] = formatdate(usegmt=True)
    message['Message-ID'] = make_msgid(domain=sender.split('@')[1])
    message.set_content('Environment: ' + result['environmentId'] + '\n'
                        'State: ' + result['state'] + '\n'
                        'Preview: ' + result['url'] + '\n'
                        'Expiry (UTC): ' + str(result.get('expiresAt') or 'not recorded') + '\n\n'
                        'Retrieve the initial Bootstrap password in Azure Key Vault:\n'
                        + credential['portalUrl'] + '\nSecret: ' + credential['secretName'] + '\n\n'
                        'Open the current secret version and select Show Secret Value.\n'
                        'Azure authentication and Key Vault read permission are required.\n'
                        'Use the account name configured by the selected Bootstrap profile.\n')
    context = ssl.create_default_context()
    connect = smtplib.SMTP_SSL if mode == 'ssl' else smtplib.SMTP
    kwargs = {'host': host, 'port': port, 'timeout': 20}
    if mode == 'ssl':
        kwargs['context'] = context
    with connect(**kwargs) as client:
        if mode == 'starttls':
            client.ehlo()
            client.starttls(context=context)
            client.ehlo()
        client.login(username, password)
        refused = client.send_message(message, from_addr=sender, to_addrs=recipients)
        preview.require(not refused, 'Preview email was not accepted for every configured recipient.')


def finish(result, request, operation, settings):
    if not enabled(settings) or 'bootstrapCredential' not in result:
        return result
    result = dict(result)
    credential = result.pop('bootstrapCredential')
    result['bootstrapCredentialDelivery'] = 'email'
    if operation != 'deploy' or not result.get('url'):
        return result
    try:
        preview.require(result.get('bootstrapCredentialPublished') is True
                        and result.get('environmentId') == request['environmentId']
                        and result.get('sourceSha') == request['sourceSha']
                        and result['state'] in ('running', 'unhealthy', 'drifted', 'provisioning')
                        and (result['state'] == 'running' or result.get('administrationReady') is True),
                        'Only verified preview access can trigger an email.')
        preview.require(re.fullmatch(r'https://dev-' + re.escape(request['environmentId']) + r'\.[a-z0-9.-]+', result['url']),
                        'Invalid protected preview URL.')
        azure_credentials.validate_public(request, credential)
        send(settings, result, credential)
        result['bootstrapCredentialDelivery'] = 'email-submitted'
    except (ValueError, TypeError, KeyError, OSError, smtplib.SMTPException):
        # Never re-export the public credential reference or provider/SMTP response.
        # SMTP handoff failure does not invalidate an otherwise usable deployment.
        result['bootstrapCredentialDelivery'] = 'email-failed'
    return result
