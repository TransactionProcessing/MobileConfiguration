# MobileConfiguration

Open Scalar at `/scalar` for the interactive, generated API reference. See [the API and DTO reference](docs/api.md) for endpoint routes, request and response shapes, enum values, and examples.

## Development

Install the .NET 11 SDK (version 11.0.100 or later in the 11.0 feature band). The repository pins the SDK in `global.json`.

```sh
dotnet restore MobileConfiguration.sln
dotnet build MobileConfiguration.sln --configuration Release
```

## HTTPS rollout

The service listens on HTTPS port `9200`. The shared certificate extension reads `ServiceOptions:KestrelOptions`. Supply the CA-issued PFX using `ServiceOptions__KestrelOptions__Path` and the password through the deployment secret provider using `ServiceOptions__KestrelOptions__Password`. Do not commit the certificate or password. The development certificate is stored at `C:\ProgramData\TransactionProcessing\Certificates\Development\server.pfx`; staging uses `C:\ProgramData\TransactionProcessing\Certificates\Staging\server.pfx`.

### Certificate renewal

Live rotation is enabled by default. The shared package checks for a replacement every five seconds during the final hour of the active certificate's validity. Override the window with `ServiceOptions__KestrelOptions__ReloadBeforeExpiry` (a positive .NET time span), or disable rotation with `ServiceOptions__KestrelOptions__ReloadEnabled=false`.

Atomically replace the PFX at the configured path, retaining its password where possible. A changed password requires a configuration provider that refreshes in the running process. Environment variable changes require a restart. Ensure the service identity can read the replacement file and its private key.

New TLS handshakes use the validated replacement on HTTP/1.1 and HTTP/2. Existing connections continue using their established TLS session, and resumed sessions may retain earlier authentication state. Invalid or unavailable replacements leave the current certificate active while the service retries. Monitor reload warnings and expiry, since clients may reject the certificate after expiry. Explicit Kestrel endpoint certificates and HTTP/3 do not use this shared rotation mechanism.

The development and staging health monitoring URLs use the service IPs covered by the CA certificate SANs. Callers and probes must trust the private CA and connect using the certificate's matching host name or IP address.
