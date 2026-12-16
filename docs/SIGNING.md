# Code signing (Windows)

Release builds can be signed with **Azure Artifact Signing** (formerly Trusted
Signing), so Windows shows the publisher's name instead of "Unknown publisher"
in the UAC prompt and the file's properties. Until it is set up, the release
workflow skips signing and builds unsigned, as before.

## One-time setup in Azure

1. In the Azure portal, create an **Artifact Signing account** (the Basic tier
   is about $10 a month) and note its region's endpoint, such as
   `https://eus.codesigning.azure.net/`.
2. Complete **identity validation** (Public Trust, individual or organization).
   The validated name is what Windows shows as the publisher.
3. Create a **certificate profile** (Public Trust) from that validation.
4. Create an **app registration** in Microsoft Entra ID with a client secret,
   and give it the **Artifact Signing Certificate Profile Signer** role (called "Trusted Signing Certificate Profile Signer" in older portals) on the
   signing account.

## One-time setup in GitHub

Under **Settings → Secrets and variables → Actions** for this repository:

| Kind     | Name                       | Value                                        |
| -------- | -------------------------- | -------------------------------------------- |
| Secret   | `AZURE_TENANT_ID`          | The Entra tenant (directory) ID              |
| Secret   | `AZURE_CLIENT_ID`          | The app registration's client ID             |
| Secret   | `AZURE_CLIENT_SECRET`      | The app registration's client secret         |
| Variable | `AZURE_SIGNING_ENDPOINT`   | The account's endpoint URL                   |
| Variable | `AZURE_SIGNING_ACCOUNT`    | The signing account name                     |
| Variable | `AZURE_SIGNING_PROFILE`    | The certificate profile name                 |

Setting `AZURE_SIGNING_ACCOUNT` turns signing on. The Windows job then runs
`scripts/build-release.ps1 -Step Publish`, signs the staged `StreamEdge.exe`,
checks the signature, and runs `-Step Package` to zip it. `libmpv-2.dll` is a
third-party library and is not signed with this certificate.

## Notes

- Signatures are timestamped, so they stay valid after the short-lived
  certificate expires.
- SmartScreen may still warn about a new release until it has built up
  download reputation; signing every release with the same identity helps.
