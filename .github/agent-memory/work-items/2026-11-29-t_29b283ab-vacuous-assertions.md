---
kind: work-item
date: 2026-11-29
area: auth
card: t_29b283ab
title: "Two AccountProvisioningServiceTests assertions could not fail, and now do"
---

### Session — the vacuous `Result?.Failure` idiom is gone (card t_29b283ab)

Follow-up to PR #344 (`t_610047dd`). Two assertions in
`Veldrath.Server.Tests/Features/Auth/AccountProvisioningServiceTests.cs` used `context.Result?.Failure.Should()…`.
The null-conditional collapses the whole expression to a null subject when `context.Result` is null, so
`NotBeNull()` passed on an accepted token. Both tests were green with the production branch they name disabled.

#### What changed

- `Enrichment_Fails_When_Subject_Is_Not_A_Guid` (`:224`): now `context.Result.Should().NotBeNull(…)` then
  `context.Result!.Failure!.Message.Should().Be("Account identifier claim is missing or is not a GUID.")` — the
  same shape `JwtClaimsEnrichmentTests.NonGuidSubject_FailsTheToken` uses.
- `Enrichment_ChecksTheSnapshotEvenWhenTheTokenAlreadyCarriesRoles` (`:249`): now asserts `Result` is non-null and
  the failure message is exactly `"This account is not permitted to use the API."`, which also pins that the
  moderation note (`user.BanReason = "banned after minting"`) is not echoed back.

No production change. `Enrichment_Adds_Role_And_Permission_Claims_To_Identity_Only_Token` (`:208`) keeps
`context.Result?.Failure.Should().BeNull()`: that form cannot pass on a rejection, so it is not vacuous; it asserts
"not refused" and the positive half is carried by the claim assertions under it.

#### Rule this leaves behind

An assertion on the *presence* of a rejection must assert `Result` itself, never `Result?.Failure`. The `?.` form
is only safe for `BeNull()`.

#### Verification

- Focused suite (`--filter FullyQualifiedName~AccountProvisioningServiceTests`): 8 passed.
- Negative controls, production file mutated and then reverted with `git checkout --`:
  ban branch disabled (`if (false && snapshot.IsActivelyBanned(…))`) → `Enrichment_ChecksTheSnapshotEvenWhen…`
  fails with `Expected context.Result not to be <null>`; GUID rejection removed (falls through with
  `accountId = Guid.Empty`) → `Enrichment_Fails_When_Subject_Is_Not_A_Guid` fails the same way. In both runs
  `Result` was null, which is exactly the state that made the old assertion pass.
- Gates on the clean tree: `dotnet test Veldrath.Server.slnx` → 6859 passed, 0 failed (1158 shared, 2748 engine,
  733 data, 2220 server); `dotnet format Veldrath.Server.slnx --verify-no-changes` → exit 0.
