# CLAUDE.md

Guidance for working in this repo.

## What this is

AsaGoldBff is the backend-for-frontend (BFF) for [ASA.gold](https://www.asa.gold), a gold tokenisation project on Algorand. It is an ASP.NET Core (net10.0) Web API that sits between the frontend ([gold-asa-frontend](https://github.com/scholtz/gold-asa-frontend)) and the [AsaGoldRepository](https://github.com/scholtz/AsaGoldRepository) service. It handles user account lookup, email verification, and an IPFS caching proxy.

## Layout

- `AsaGoldBff/` – the web app
  - `Program.cs` – all DI/config wiring: Swagger, ARC-14 Algorand auth, CORS (required, throws if `Cors` is empty), `Admins`, and email sender selection
  - `Controllers/ApiController.cs` – `api/v1/*` endpoints (account, send-verification-email, verify-code-from-email, update-profile, profile, rfq, rfq/{id}, dao-managed-accounts); all are `[Authorize]`d except `dao-managed-accounts`, which is anonymous; `[Authorize]` uses ARC-14 auth (only this controller has auth attributes)
  - `Controllers/IpfsController.cs` – `GET /ipfs/{hash}`: memory cache -> local `ipfs/` disk cache -> a race of all network sources, first successful answer wins and the rest are cancelled (`Ipfs:TimeoutSeconds`, default 30, then 404). Sources: the git mirror (`Ipfs:GitHubUrl`, default the `ipfs` branch of `scholtz/gold-asa-frontend`, which holds every project file as `{hash}.{ext}` plus a descriptor `{hash}.meta.json` with `file`, `contentType` and `sha256`; the mirror is read in two steps, descriptor then file, and the file must match the descriptor's sha256), the private IPFS node (`Ipfs:IpfsUrl`, only if `IpfsUrl`, `User` and `Password` are all set) and the public gateways (`Ipfs:Gateways`). A hit is cached in memory and on disk and, unless it came from the private node, pinned to it in the background (only if `ApiUrl`, `User` and `Password` are all set). The content type is detected from the bytes (the mirror serves `text/plain`); empty bodies and html pages (dead gateways answer 200 with a parking page) are never served or cached. The endpoint is anonymous, has no rate limit, and is `[DisableCors]` + always sends `Access-Control-Allow-Origin: *` so that responses replayed by the response cache keep the header
  - `Controllers/Email/` – `IEmailSender` implementations (note: `SendGridEmailSender.cs` declares class `SendGridController`); Program.cs picks the first configured: MailGun > Azure > SendGrid > RabbitMQ > `NoEmailSender`
  - `UseCase/` – business logic (`AccountUseCase`, `EmailValidationUseCase`), registered as singletons
  - `Model/` – DTO folders: `Config` (`BFFOptions`, `IpfsOptions`), `Settings` (email/SMS provider configs), `Email`, `SMS`, `Cache`, `Result`, `Auth`
  - `OpenAPIs/swagger.json` – the AsaGoldRepository spec; NSwag generates the `AsaGoldRepository.Client` from it at build time (namespace `AsaGoldRepository`). Do not hand-edit generated code; update the JSON instead.
  - `doc/readme.md` – loaded at startup as the Swagger description (copied to output)
  - `EmailTemplates/` – Handlebars HTML templates (copied to output)
- `AsaGoldBffTests/` – NUnit + Moq tests (`EmailValidationUseCaseTests`, `IpfsControllerTests`, `StartupSmokeTests`)
- `.github/workflows/compose.yaml` – on push to `master`, SSHes to the server and runs `deploy.sh`. **Merging to master deploys.**

## Commands

Run from the repo root (`AsaGoldBff.sln`):

```
dotnet restore
dotnet build
dotnet test
dotnet run --project AsaGoldBff        # Swagger UI at /swagger
docker build -f AsaGoldBff/Dockerfile .  # build context is the repo root
```

The projects target **net10.0** (Dockerfile uses the 10.0 SDK/aspnet images). Tests: `StartupSmokeTests` boot the app in-process (Swagger generation, auth); `EmailValidationUseCaseTests` are `[Explicit]` integration tests needing AsaGoldRepository on `https://localhost:44333` and Algorand testnet, run them with `dotnet test --filter Category=Integration`.

## Configuration

`appsettings.json` holds defaults. Secrets must come from user-secrets / environment, never committed (`UserSecretsId` is set on the web project). Notable sections: `BFF`, `AlgorandAuthentication` (algod server/token), `Ipfs` (`IpfsUrl`, `ApiUrl`, `User`, `Password`, `GitHubUrl`, `Gateways`, `TimeoutSeconds`), `Cors`, `Admins`, and one email provider section (`MailGun`, `Azure`, `SendGrid`, `RabbitMQEmail`). Logging uses NLog (`nlog.config`).

## Conventions and gotchas

- Controllers stay thin; put logic in `UseCase/` and inject via constructor.
- New email providers: implement `IEmailSender` and add a block in the `#region Email` chain in `Program.cs`.
- Keep `IpfsController` testable: its constructor takes `IMemoryCache`, `ILogger`, `IOptions<IpfsOptions>` and an optional `IHttpClientFactory` (all outbound requests go through the named client `IpfsController.HttpClientName`; tests inject a fake handler). Its disk cache writes to a relative `ipfs/` directory (relative to the process working directory, e.g. `AsaGoldBff/ipfs` under `dotnet run`; it is not git-ignored, so never commit it); tests that touch it must clean it up (`IpfsControllerTests` run in a temp working directory).
- `IpfsController` allow-lists the route `hash` (`^[A-Za-z0-9]{1,128}$`, 400 otherwise) before it is used in file paths, the cache key or outbound URLs; keep that check first. Errors (400/404) are returned with `Cache-Control: no-store`. Content from the gateways is not verified against the hash; the git mirror is trusted because only repo maintainers can write to it. New project files (new coins) must be added to the `ipfs` branch of `scholtz/gold-asa-frontend` (see its README), otherwise they depend on the IPFS gateways. `ipfs.io`/`dweb.link` no longer serve plain HTTP clients.
- Some files (e.g. `IpfsController.cs`) carry a UTF-8 BOM; check with `head -c3 file | xxd` before rewriting a file. `.gitattributes` only sets `* text=auto`, so git normalises line endings; keep each file's existing BOM and don't mass-convert endings.
- New tests should not hit the network or real providers; mock `IEmailSender`, repository clients, etc., and use a fake `IHttpClientFactory` for `IpfsController`.
- Never push to master directly: work on a feature branch and open a PR; master auto-deploys, and CI does not build or run tests (the workflow only SSHes and runs `deploy.sh`), so run `dotnet build` and `dotnet test` locally before merging, plus `docker build -f AsaGoldBff/Dockerfile .` to catch Dockerfile/asset problems; `deploy.sh` lives on the server, not in this repo, so build failures there are not visible from here.
