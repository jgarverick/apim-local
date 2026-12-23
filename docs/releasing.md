# Release apim-local

To cut a release, add one of these labels to a pull request before you merge it:

| Label | Next version after `v1.2.3` |
| --- | --- |
| `release: patch` | `v1.2.4` |
| `release: minor` | `v1.3.0` |
| `release: major` | `v2.0.0` |

After the merge, the [`Tag release`](../.github/workflows/tag-release.yml) workflow waits for CI to pass on
`main`, tags the merge commit, and starts the `Release` workflow. A merge without a label isn't released
on its own; it ships with the next release.

If CI fails on `main`, re-run it or merge a fix, and the tag follows when CI passes. The largest label
since the latest release counts, so the fix doesn't need one. CI skips a merge that changes only
documentation, so a label there takes effect with the next merge that runs CI.

You can also push a tag yourself, such as `v1.1.0` or a pre-release.

The `Release` workflow builds everything at the tag's version and checks that the tool and the image
report it. Once every part builds, it publishes:

- The .NET tool and the Aspire packages to NuGet
- The image to GitHub Container Registry, tagged with the version and `latest`
- The VS Code extension to the Visual Studio Marketplace and Open VSX
- A GitHub release with the `.nupkg` and `.vsix` attached

A tag with a pre-release suffix, such as `v1.1.0-rc.1`, publishes the tool and the image and makes a
pre-release on GitHub with the `.vsix` attached, but doesn't publish the extension: the Marketplace and
Open VSX accept only `major.minor.patch` versions. To build everything without publishing, run the
workflow manually with its **publish** option off. Enter a version, or leave it empty to use the commit's MinVer version.

## Versions

[MinVer](https://github.com/adamralph/minver) derives every version from git tags, so the tag is the
only place you set one. `Directory.Build.props` adds MinVer to every .NET project with the `v` tag
prefix:

- **On a tag:** the build gets the tag's version, such as `1.1.0` on `v1.1.0`.
- **Between tags:** the build gets a prerelease version past the last tag, such as `1.1.1-alpha.0.4`
  four commits after `v1.1.0`, so a local or CI build is never mistaken for a release.
- **In a release:** the workflow's `version` job runs `minver-cli` once and passes the result to the
  other jobs: to .NET as `MinVerVersionOverride`, to the image as the `VERSION` build argument, and to
  the extension through `npm version`. The extension uses only the `major.minor.patch` part of that
  version for its npm package version and `.vsix` filename; the tool and image keep MinVer's full
  prerelease version. For a tag, the workflow fails if MinVer's version doesn't match the tag.
- **For the Azure API Management bridge:** `ApimLocal.Aspire.Hosting.AzureApiManagement` adds `-preview` to a release's
  version, such as `1.4.0-preview`, while Microsoft's integration is in preview. A target in its project does this.
- **In a container build:** the build context has no git history, so `docker build` without a
  `VERSION` argument gets `0.0.0-local`.

MinVer needs the tags, so CI checks out with full history (`fetch-depth: 0`). If you clone with
`--depth`, run `git fetch --unshallow --tags` before building, or the version falls back to
`0.0.0-alpha.0`.

`extension/package.json` keeps a `version` because npm requires one, but releases overwrite it.

## Publishing setup

No publishing keys for NuGet or the Marketplace are stored in the repository: both use trusted
publishing, which exchanges the workflow's GitHub token for a short-lived key. Before the first
release:

1.  On nuget.org, open your user menu, select
    [**Trusted Publishing**](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), and create
    a policy with these values:

    - **Repository Owner:** `jgarverick`
    - **Repository:** `apim-local`
    - **Workflow File:** `release.yml`
    - **Environment:** leave empty

1.  In the repository's **Settings** > **Secrets and variables** > **Actions**, add a
    `NUGET_USER` secret with your nuget.org profile name, not your email address.
1.  In the [Visual Studio Marketplace publisher management page](https://marketplace.visualstudio.com/manage),
    open the `jgarverick` publisher, select **Trusted Publishing**, and create a policy with the same
    repository owner, repository, and workflow, and no environment.
1.  Optional: to publish to [Open VSX](https://open-vsx.org), for VSCodium and other editors that
    use it, sign in there with GitHub, sign the publisher agreement, create the `jgarverick`
    namespace, and add an access token as the `OVSX_PAT` secret. Without the secret, the workflow
    skips Open VSX.
