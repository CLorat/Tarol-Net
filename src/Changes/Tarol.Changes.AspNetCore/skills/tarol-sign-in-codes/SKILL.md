---
name: tarol-sign-in-codes
description: >-
  Use when a person must confirm a change with a one-time code sent by e-mail (a release, a payout), because the identity provider has no
  second factor, or when Tarol must send e-mail. Covers AddSignInCodes, SignInCodeOptions, UseTarolSignInCodes, MapTarolSignInCodes
  (POST /sign-in-codes), the factor "email" of FreshSignIn, IMailSender, AddSmtpMail (Tarol:Mail). Do not write codes of your own into
  aggregates or endpoints, and do not send a code to an address from the request.
---
# One-time codes by e-mail

## Rules

1. Prefer the identity provider's second factor (`"hwk"`, `"mfa"`). A code by e-mail is weaker: whoever has the person's open browser often has
   their mailbox too.
2. The change names the factor: `roles.FreshSignIn<ReleaseVersion>(TimeSpan.FromMinutes(5), "hwk", "mfa", "email")`. Without `"email"` there no
   code is offered or taken. `roles.SignIn.SecondFactors.Add("email")` accepts it for every rule that says only `secondFactor: true`.
3. All four are needed: `AddSmtpMail()` (or a singleton `IMailSender` of your own), `AddSignInCodes()`, `app.UseTarolSignInCodes()` after
   `UseAuthentication()`, `app.MapTarolSignInCodes()`.
4. The server is configuration: `Tarol:Mail:Host`, `Port` (587), `From`, `FromName`, `User`, `Password` (from a secret store), `Tls` (true). Or leave all of it out and add
   `AddAdminSettings()`: an administrator sets the server in the application (skill `tarol-operations`).
5. The address is the token's `email`, else the one of the users directory (`AddUserNames`); `SignInCodeOptions.Address` replaces the rule.
   Never take it from the request.
6. A code is for one change of one aggregate and one person, 5 minutes, 5 wrong tries, 6 an hour (`SignInCodeOptions`). It replaces the
   fresh sign-in, never the grant.

## Example

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Checklist>())
    .UseNpgsqlStore(connectionString)
    .AddSecurity(roles =>
    {
        roles.Role("admin").May<ReleaseVersion>();
        roles.FreshSignIn<ReleaseVersion>(TimeSpan.FromMinutes(5), "hwk", "mfa", "email");
    })
    .AddEndpoints()
    .AddUserNames()
    .AddSmtpMail()
    .AddSignInCodes();

var app = builder.Build();
app.UseAuthentication();
app.UseTarolUserNames();
app.UseTarolSignInCodes();
app.UseAuthorization();
app.MapChanges();
app.MapTarolSignInCodes();
```

tarol-client reads the challenge, and tarol-components' `ChangeForm` shows "Send a code by e-mail" and the field for it.

## Common mistakes

| Mistake | What happens |
|---|---|
| no `IMailSender` | `MapTarolSignInCodes` throws at startup; `Tarol:Mail:Host` or `From` missing: the same, except with `AddAdminSettings()` (503 until it is set) |
| `AddSignInCodes()` but no `"email"` in the change's rule | the challenge offers no code, `POST /sign-in-codes` answers 400 |
| `UseTarolSignInCodes()` before `UseAuthentication()` | nobody is signed in yet: the code is not read, 401 again |
| the token has no `email`, and the directory knows none | 403 `Auth.NoEmail`: add the claim to the access token |
| an address the identity provider has not verified (`email_verified: false`) | 403 `Auth.NoEmail` |
| the mail server refuses | 503 `Auth.CodeNotSent`, log event 1010 without address and code |
| port 465 | not supported: 587 with STARTTLS, or an `IMailSender` of your own |

## AOT

No reflection. The AOT smoke app of Tarol.Changes.AspNetCore uses it with 0 IL warnings.
