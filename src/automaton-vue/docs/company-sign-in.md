---
title: Company sign-in with Google
description: Step by step, from an empty Google account to the first person signed in with their work account.
order: 165
---

# Company sign-in with Google

This guide takes a system administrator who has never used Google Cloud from an empty Google account to the first person signed in. For what company sign-in does and does not cover, see [Company sign-in](security.md#company-sign-in). The examples use `example.com`; use your own domain.

1. **Get a Google account for the company.** Google Workspace works. Without it, Cloud Identity Free is enough. Google asks you to prove the domain with a TXT record at your DNS provider. Leave the MX records as they are, so email keeps working.
2. **Create the project.** Sign in to the Google Cloud console as the company administrator (for example `admin@example.com`) and create a project inside the company's organisation, not in a personal account.
3. **Set up the consent screen.** Under **APIs & Services → OAuth consent screen** choose the audience **Internal**. Accounts outside the company then see "Access blocked" from Google (`org_internal`), which is right.
4. **Create the client.** Open Studio, **Settings → Company sign-in**, and copy the **Sign-in redirect URL** and the **Test redirect URL**. In the Google Cloud console open **APIs & Services → Credentials → Create credentials → OAuth client ID**, choose the type **Web application** and add both addresses as **Authorized redirect URIs**. Copy the client ID and the client secret.
5. **Enter the values in Studio.** Under **Settings → Company sign-in** choose **Google Workspace**, enter the **Domain** (`example.com`), the **Client ID** and the **Client secret**, and press **Save**.
6. **Test.** Press **Test** and sign in with a company account such as `you@example.com`, not a personal Gmail address. When the test passes, Studio shows "The test passed. These settings are in use." and the state reads **On**.
7. **Invite people.** Under **People → Invite people** invite each person with exactly the address of their work account. Company sign-in never creates accounts. The person accepts the invitation by signing in with that work account.

## When someone leaves

Automaton asks Google again when it renews a person's session, so access ends at the next renewal, not at once. A session renews when its access token runs out: 120 minutes, plus 5 minutes of allowed clock difference, so at most about 2 hours 5 minutes. If Google cannot be reached at that moment, the person stays signed in for up to 24 hours since the last successful check.

Also disable the person in Automaton. That is the step that stops API keys, which do not pass through Google, and it does not wait for a renewal.
