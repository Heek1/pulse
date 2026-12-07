# Releasing the SDKs

Both SDKs are published as `pulse-llm`: on PyPI (imported as `pulse`) and on
npm. Releases come only from
[`publish-sdks.yml`](../.github/workflows/publish-sdks.yml), which uses trusted
publishing, so there are no registry tokens to create or store
([decision 0033](decisions/0033-publishing-the-sdks.md)).

## One-time setup

1. **GitHub environments.** In the repository's settings, create the
   environments `pypi` and `npm`. Add yourself as a required reviewer on both,
   and limit them to the tags `python-sdk/v*` and `typescript-sdk/v*`.
2. **PyPI.** Under *Your projects → Publishing → Add a pending publisher*,
   enter:
   - project `pulse-llm`;
   - owner `Heek1`, repository `pulse`;
   - workflow `publish-sdks.yml`, environment `pypi`.
3. **npm.** On the `pulse-llm` package's settings page, under *Trusted
   publishing*, add a GitHub Actions publisher with the same repository,
   workflow `publish-sdks.yml` and environment `npm`. If npm does not let you
   add one before the package exists, publish the first version by hand first:
   ```bash
   npm login
   cd sdk/typescript && npm ci && npm publish --access public
   ```
   After that, add the trusted publisher. Under *Publishing access*, also
   choose to require two-factor authentication and disallow tokens.

## Each release

1. Raise the version in a pull request:
   - Python: `sdk/python/pyproject.toml` and `src/pulse/_version.py`.
   - TypeScript: `sdk/typescript/package.json` (run `npm install --package-lock-only`) and `src/version.ts`.
2. After it is merged, tag `main` and push the tag:
   ```bash
   git tag python-sdk/v0.2.0 && git push origin python-sdk/v0.2.0
   git tag typescript-sdk/v0.2.0 && git push origin typescript-sdk/v0.2.0
   ```
3. Approve the waiting deployment in the Actions tab. The build job has
   already run the SDK's checks. The publish job then uploads exactly the files
   the build job made.
