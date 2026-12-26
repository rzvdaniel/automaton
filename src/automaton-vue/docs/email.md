---
title: Set up email
description: What needs email on an Automaton server, what to get first, the DNS records, and the Studio settings, with the common errors.
order: 6
---

# Set up email

A fresh server cannot send email. Until you set it up, invitations, password resets and alerts reach nobody. This page takes about fifteen minutes plus the time your provider needs to verify your domain.

> **AI agent?** You can explain every step and read the labels below. The person types the SMTP password in Studio themselves. Never ask for it in chat.

## What needs email

- **Invitations.** **People → Invite people** (account invitations, team invitations) and project member invitations.
- **Password resets.** **Forgot password** on the sign-in page, and the confirmation and welcome messages for new accounts.
- **Alerts.** Backup alerts to the addresses you set under **Backups → Alerts**.
- **Apps with `notify:email`.** An app can send email through the server only after you approve that permission.

Without email, **People → Create with password** still works: you choose a password, the account is ready at once and no message is sent. Give the person the password in a safe way. Sign-in, apps and backups do not need email.

## What to get first

1. **An email provider that gives SMTP access.** You need a host name, a port, an account name and a password.
2. **A sender address on your own domain**, such as `automaton@example.com`. The server only sends; it does not receive email, so the sender needs a mailbox only if you want people's replies.

## DNS

Do this at your DNS host, so messages do not land in spam:

- Verify the domain at the provider.
- Add the SPF and DKIM records the provider shows you. Add a DMARC record too (advised).
- Keep **one SPF record per domain**. If you already have one, add the provider to it instead of creating a second.
- If the domain already receives email, leave its MX records alone. Sending needs none.

## In Studio

Sign in as a system administrator and open **Settings → Email**. A **!** on the tab means email is not set up.

| Field | What to enter |
|---|---|
| **SMTP host** | The host name from your provider. |
| **Port** | 587 uses STARTTLS, 465 uses TLS from the start. |
| **SMTP account** | The account name from your provider. |
| **SMTP password** | The password from your provider. Leave it blank later to keep the saved one. |
| **Sender email** | The address on your domain, for example `automaton@example.com`. |
| **Support email** | An address people can write to for help. |
| **Use TLS** | On for almost every provider. |
| **Test recipient email** | A real address you can read. |

Then select **Save** (the settings must be saved before the next two buttons work), **Check connection** (the server signs in to the provider) and **Send test email**. Open the test message in the inbox, not only in the spam folder.

## Common errors

- **Check connection fails.** Wrong port or TLS setting: try 587 with **Use TLS** on, or 465. Check the account name and the password.
- **The provider refuses the sender.** The **Sender email** must be on the domain you verified, or an address the provider allows.
- **The message arrives in spam.** The SPF or DKIM record is missing or wrong, or there are two SPF records. Check them at the provider.
- **Nothing connects at all.** Some hosting providers block outgoing mail ports (25, 465, 587). Ask the host to open them, or use a provider that offers SMTP on another port.

## Next

[First steps](./first-steps), step 5: invite people.
