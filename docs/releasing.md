# Releasing

How a release goes from `main` to NuGet, PyPI, npm, GitHub and the container registry. The workflow that does the
publishing is [`release.yml`](../.github/workflows/release.yml); it starts on a pushed tag that begins with `v`. This
page is what a person (or an agent) does around it. Examples use `0.1.0-preview.N`.

## Before the release commit

1. **The board says go.** A release is a decision like any other and is recorded as one.
2. **Tell the owner what is in it.** For a routine preview that is a short release note (what changed, what to look
   at), and the owner approves it before anything is tagged. A slide deck is for milestones only: `0.1.0`, a new
   package id, or a big new capability. A deck, when there is one, shows the change with screenshots.
3. `CHANGELOG.md` has everything under `## Unreleased`, written for a reader of the package, not the commit log.

## The release commit

One commit on `main`, which changes these and nothing else (the last two release commits are the pattern):

| File | Change |
|---|---|
| `CHANGELOG.md` | `## Unreleased` becomes `## 0.1.0-preview.N (YYYY-MM-DD)` (the next change starts a fresh `## Unreleased` above it) |
| `src/Directory.Build.props` | `VersionSuffix` becomes `preview.N`; `PackageValidationBaselineVersion` becomes the release just before this one (`0.1.0-preview.N-1`), so the packages are checked against what is already published |
| `README.md` | the "This installs" line, and the version column of the package table (NuGet `0.1.0-preview.N`, PyPI `0.1.0aN`, npm `0.1.0-preview.N`); a package that is new in this release also gets a link in the table |
| `docs/cli.md` | the image version in the Docker section (the tag list and the `gh attestation verify` line) |

Python's `pyproject.toml` and the npm `package.json` keep their placeholder version. The workflow sets both from the
tag when it builds, so they are not part of the commit.

## Green CI on that commit

Push the commit and wait for CI to pass on that exact commit, not on its parent and not on a branch it was merged
from. The release job rebuilds and retests, but it publishes to registries that cannot take a package back, so a red
CI is found out here, not there.

## Tag and publish

```
git tag -a v0.1.0-preview.N -m "0.1.0-preview.N"
git push origin v0.1.0-preview.N
```

The tag is annotated and its name is `v` plus the version. Pushing it runs `release.yml`:

1. `binaries` builds the standalone CLI for six platforms; `python-package` and `npm-package` test and build their
   packages with the version taken from the tag. Nothing is published yet.
2. `publish` builds, tests and packs the .NET packages, then pushes them to nuget.org (trusted publishing, no stored
   key, `--skip-duplicate`). It waits for the three jobs above, because a NuGet version cannot be undone.
3. After `publish`: `pypi` and `npm` upload the files built in step 1 (each only when its repository variable,
   `PUBLISH_PYPI` or `PUBLISH_NPM`, is `true`), `docker` pushes `ghcr.io/gr-ant/topwater` with a signed attestation,
   and `github-release` creates the GitHub release with the six binaries and their checksums.

### How the versions line up

| Tag | NuGet and npm | PyPI | npm tag | GitHub release |
|---|---|---|---|---|
| `v0.1.0-preview.N` | `0.1.0-preview.N` | `0.1.0aN` (PEP 440 would turn "preview" into `rcN`, so the workflow writes an alpha) | `next`, and `latest` while there is no stable release | marked prerelease |
| `v0.1.0` | `0.1.0` | `0.1.0` | `latest` | normal release |

Container tags are the version, `preview` (the newest release of any kind) and, for a stable tag, `latest`.

## When a publish step fails halfway

Look at which registries already have the version before touching anything.

- **Nothing was published** (the failure was in a build or test job, or in `publish` before the push): fix the cause on
  `main`, wait for green CI on the fix, then move the tag to the new commit and push it again with `--force`. No one
  has seen a release, so this loses nothing.
- **Only duplicates would be published again**: the same applies. `dotnet nuget push --skip-duplicate` passes over
  packages nuget.org already has, so a re-run after a partial push publishes the rest. Moving the tag is acceptable
  only when everything already published is identical to what the moved tag will build, that is, when the fix did not
  touch the packaged code.
- **A registry has a package built from the old commit and the fix changes that package**: do not move the tag. That
  version is spent. Release the next number (`preview.N+1`) with the fix, and say so in its changelog entry.

A failed `pypi`, `npm`, `docker` or `github-release` job can be re-run from the Actions page on its own, since it only
uploads artefacts the earlier jobs already built. PyPI and npm refuse to overwrite a version, which is the same rule
as above.

## After

Open the package pages and run the install line from the README once, from a clean directory, to see that what was
published is what you meant to publish.
