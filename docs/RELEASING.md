# Releasing the SDKs

Both SDKs are published as `pulse-llm`: on PyPI (imported as `pulse`) and on
npm. Releases come only from
[`publish-sdks.yml`](../.github/workflows/publish-sdks.yml), which uses trusted
publishing, so there are no registry tokens to create or store
([decision 0033](decisions/0033-publishing-the-sdks.md)). On npm the workflow
only stages a release: it goes live when a maintainer approves it with 2FA
([decision 0040](decisions/0040-staged-npm-releases.md)).

## One-time setup

1. **GitHub environments.** In the repository's settings, create the
   environments `pypi` and `npm`. Add yourself as a required reviewer on
   `pypi`. `npm` needs no reviewer: a staged version goes live only when you
   approve it on npm with 2FA. Under *Deployment branches and tags*, choose
   *Selected branches and tags* and add a rule of type **Tag**, not Branch:
   `python-sdk/v*` for `pypi` and `typescript-sdk/v*` for `npm`.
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

## Each release

1. Raise the version in a pull request:
   - Python: `sdk/python/pyproject.toml` and `src/pulse/_version.py`.
   - TypeScript: `sdk/typescript/package.json` (run `npm install --package-lock-only`) and `src/version.ts`.
2. After it is merged, tag `main` and push the tag:
   ```bash
   git tag python-sdk/v0.2.0 && git push origin python-sdk/v0.2.0
   git tag typescript-sdk/v0.2.0 && git push origin typescript-sdk/v0.2.0
   ```
3. **PyPI only:** approve the waiting deployment in the Actions tab. The npm
   publish job starts by itself. Either way, the build job has already run the
   SDK's checks, and the publish job uploads exactly the files it made.
4. **npm only:** the publish job stages the version. On npmjs.com, open
   *Staged Packages* in your account settings (or run
   `npm stage list pulse-llm`), check that its SHASUM is the one the build
   job's *Pack* step printed, and approve it with 2FA. Until then nobody can
   install it; `npm stage reject` removes a staged version instead.

## When a publish job fails

Both registries record a provenance signature in Rekor, sigstore's public
transparency log. When Rekor refuses new entries, the job fails with
`error creating tlog entry` before anything is uploaded. The npm job retries
this itself, six times a minute apart; the PyPI job does not.

If the job still fails, check [status.sigstore.dev](https://status.sigstore.dev).
Once Rekor works again, re-run only the failed job (a PyPI job waits for your
approval once more):

```bash
gh run rerun <run id> --failed
```

A re-run uses the workflow from the tagged commit, so a fix to the workflow
reaches only the next version.
