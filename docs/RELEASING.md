# Releasing Pulse and its SDKs

The Python and TypeScript SDKs are published as `pulse-llm`: on PyPI (imported
as `pulse`) and on npm. The .NET SDK is published as `Pulse.Llm` on NuGet.
Releases come only from
[`publish-sdks.yml`](../.github/workflows/publish-sdks.yml), which uses trusted
publishing, so there are no registry tokens to create or store
([decision 0033](decisions/0033-publishing-the-sdks.md),
[decision 0046](decisions/0046-publishing-the-dotnet-sdk.md)). On npm the
workflow only stages a release: it goes live when a maintainer approves it
with 2FA ([decision 0040](decisions/0040-staged-npm-releases.md)).

Pulse itself is released as a tag, its notes and its container images on
GitHub: see [the last section](#releasing-pulse-itself).

## One-time setup

1. **GitHub environments.** In the repository's settings, create the
   environments `pypi`, `npm` and `nuget`.
   - **Reviewers.** Add yourself as a required reviewer on `pypi` and `nuget`.
     `npm` needs no reviewer: a staged version goes live only when you approve
     it on npm with 2FA.
   - **Tags.** Under *Deployment branches and tags*, choose *Selected branches
     and tags* and add a rule of type **Tag**, not Branch: `python-sdk/v*` for
     `pypi`, `typescript-sdk/v*` for `npm` and `dotnet-sdk/v*` for `nuget`.
2. **PyPI.** Under *Your projects → Publishing → Add a pending publisher*,
   enter:
   - project `pulse-llm`;
   - owner `Heek1`, repository `pulse`;
   - workflow `publish-sdks.yml`, environment `pypi`.
3. **npm.** Turn on two-factor authentication for your npm account first: npm
   refuses to publish without it. A trusted publisher can only be added to a
   package that exists, so publish the first version by hand:
   ```bash
   npm login
   cd sdk/typescript && npm ci && npm publish --access public
   ```
   Then, on the package's *Settings* page:
   - under *Trusted Publisher*, add GitHub Actions with owner `Heek1`,
     repository `pulse`, workflow `publish-sdks.yml` and environment `npm`.
     Leave its allowed actions at `npm stage publish` only;
   - under *Publishing access*, require two-factor authentication and disallow
     tokens.

   A new trusted publisher must take part in a successful publish within two
   days, or npm expires it and it has to be deleted and added again. Release a
   version through the workflow (below) soon after adding it.
4. **NuGet.**
   - **Account.** Sign in to nuget.org and turn on two-factor authentication.
   - **Policy.** Under your username, open *Trusted Publishing* and add a
     policy owned by your account, with:
     - repository owner `Heek1`, repository `pulse`;
     - workflow file `publish-sdks.yml` (the file name only);
     - environment `nuget`.

     If the form asks for scopes, allow pushing new packages and new versions
     of `Pulse.Llm`.
   - **Secret.** In the `nuget` environment on GitHub, add the secret
     `NUGET_USER` with your nuget.org username. That is the profile name of
     whoever created the policy, not an email address.
   - **No hand publishing.** Unlike npm, the first version needs none: the
     policy lets the workflow push a new package.
   - **Temporary policy.** If nuget.org shows the policy as temporarily
     active, release within its seven days, or restart the window.
   - **README.** Before the first tag, switch the SDK's README from building
     from source to `dotnet add package Pulse.Llm` in a pull request.

## Each release

1. Raise the version in a pull request:
   - Python: `sdk/python/pyproject.toml` and `src/pulse/_version.py`.
   - TypeScript: `sdk/typescript/package.json` (run `npm install --package-lock-only`) and `src/version.ts`.
   - .NET: `<Version>` in `sdk/dotnet/src/Pulse.Llm/Pulse.Llm.csproj`.
   For Python, also run `tests/test_langchain_real.py` in a scratch environment
   with the newest `langchain-core` and `langgraph`: CI cannot install them
   (decision 0056).
2. After it is merged, tag `main` and push the tag:
   ```bash
   git tag python-sdk/v0.2.0 && git push origin python-sdk/v0.2.0
   git tag typescript-sdk/v0.2.0 && git push origin typescript-sdk/v0.2.0
   git tag dotnet-sdk/v0.1.0 && git push origin dotnet-sdk/v0.1.0
   ```
3. **PyPI and NuGet:** approve the waiting deployment in the Actions tab. The
   npm publish job starts by itself. Either way, the build job has already run
   the SDK's checks, and the publish job uploads exactly the files it made.
4. **npm only:** the publish job stages the version. On npmjs.com, open
   *Staged Packages* in your account settings (or run
   `npm stage list pulse-llm`), check that its SHASUM is the one the build
   job's *Pack* step printed, and approve it with 2FA. Until then nobody can
   install it; `npm stage reject` removes a staged version instead.
5. **NuGet only:** the publish job does three things:
   - It attests the package, its symbols and the assembly inside, with the
     SHA-256 sums the build job's *Pack* step printed.
   - It exchanges its OIDC token for a NuGet key that lasts an hour.
   - It pushes the package and its symbols.

   nuget.org checks and indexes a new version for a few minutes before it can
   be installed. Once it can, restore it in a scratch project and check the
   assembly against the attestation:
   ```bash
   dotnet new console -o pulse-check && cd pulse-check
   dotnet add package Pulse.Llm --version 0.1.0
   gh attestation verify ~/.nuget/packages/pulse.llm/0.1.0/lib/net10.0/Pulse.Llm.dll --repo Heek1/pulse
   ```

## When a publish job fails

PyPI and npm record a provenance signature in Rekor, sigstore's public
transparency log, and the NuGet job signs its attestation there before it
pushes. When Rekor refuses new entries, the job fails with
`error creating tlog entry` before anything is uploaded. The npm job retries
this itself, six times a minute apart; the PyPI and NuGet jobs do not.

If the job still fails, check [status.sigstore.dev](https://status.sigstore.dev).
Once Rekor works again, re-run only the failed job (a PyPI or NuGet job waits
for your approval once more):

```bash
gh run rerun <run id> --failed
```

A re-run uses the workflow from the tagged commit, so a fix to the workflow
reaches only the next version.

When NuGet's login step fails with `Token exchange failed`, compare the policy
on nuget.org with the job:
- `NUGET_USER` must be the username that created the policy.
- The policy must name `Heek1/pulse`, `publish-sdks.yml` and the `nuget`
  environment, and it must be active.

A NuGet job that failed after its push can be re-run safely: the push skips a
version nuget.org already has.

## Releasing Pulse itself

1. Read the [threat model](THREAT-MODEL.md) row by row against the code, and
   update its version. Update the roadmap in the [README](../README.md#roadmap).
2. Upgrade a copy of the last release, not a fresh install:
   - Start the last release in a Compose project of its own
     (`docker compose -p pulse-upgrade`, with its own ports), sign in, and send
     it the simulator's traffic.
   - Stop its worker and send more, so batches wait in the queue.
   - Start the new version on the same volumes. The totals of a past window,
     the audit log's check and the settings must be what they were, and the
     queue must empty.
3. When CI is green on `main`, tag it and write the release notes: what is new,
   how to upgrade, and what is not in it.
   ```bash
   git tag v1.1.0 && git push origin v1.1.0
   gh release create v1.1.0 --verify-tag --title "Pulse v1.1.0" --notes-file notes.md
   ```
4. The tag also starts
   [`publish-images.yml`](../.github/workflows/publish-images.yml), which builds
   the three container images, starts them and publishes them to
   `ghcr.io/heek1`
   ([decision 0053](decisions/0053-container-images.md)). Check one as a
   visitor would, signed out:
   ```bash
   docker logout ghcr.io
   docker pull ghcr.io/heek1/pulse-api:latest
   gh attestation verify oci://ghcr.io/heek1/pulse-api:latest --repo Heek1/pulse
   ```
   To publish images for a tag that has none, run the workflow by hand:
   `gh workflow run publish-images.yml -f tag=v1.1.0`.
