# Microsoft account setup for Sakana Launcher

Sakana uses Microsoft Public Client OAuth 2.0 with **Authorization Code + PKCE (S256)** via the system browser and a local loopback callback (`http://localhost:<port>`) as the primary sign-in method, with **Device Code Flow** available as a built-in fallback. Sakana never embeds or requires a `client_secret`. Players do not need to create an Entra app registration or enter a Client ID; Sakana manages its login application internally.

Launching Minecraft requires a Microsoft account that owns Minecraft: Java Edition and passes the Minecraft profile check. Sakana does not provide offline or cracked launching.

## Sign in

1. Open **Sakana Launcher → Accounts (账户)**.
2. Select **Browser Sign-In (浏览器安全登录（推荐）)** to sign in via your default browser (OAuth 2.0 PKCE + `state` verification); once approved, the browser redirects back to Sakana automatically.
3. If browser loopback is unavailable in your environment, select **Device Code Sign-In (设备代码登录（备用）)**, open the Microsoft device-code page, enter the code shown by Sakana, and click **Complete Verification (我已完成授权)**.

Sakana refreshes the account session automatically. Refresh credentials and optional proxy passwords are encrypted for the current Windows user with a dual-layer **Windows Credential Manager vault key + DPAPI (`CurrentUser`) + owner-only NTFS ACL** store. Signing out removes them. Access tokens remain in memory only and are redacted from captured game output and launcher logs.

## If Minecraft Services rejects the launcher

Microsoft sign-in can succeed while Minecraft Services rejects the launcher at the Minecraft Java account step. New launcher integrations may need review through the [official Minecraft Java Edition Game Service API process](https://help.minecraft.net/hc/en-us/articles/16254801392141). This is an application authorization issue, not a setting players can fix in Sakana.

Never share passwords, device codes, access tokens, refresh tokens, or Minecraft bearer tokens.
