# Release apim-local

To cut a release, push a tag such as `v1.0.0`. The `Release` workflow builds everything at the tag's
version and checks that the tool and the image report it. Once every part builds, it publishes:

- The .NET tool to NuGet
- The image to GitHub Container Registry, tagged with the version and `latest`
- The VS Code extension to the Visual Studio Marketplace and Open VSX
- A GitHub release with the `.nupkg` and `.vsix` attached

A tag with a pre-release suffix, such as `v1.1.0-rc.1`, publishes the tool and the image and makes a
pre-release on GitHub with the `.vsix` attached, but doesn't publish the extension: the Marketplace and
Open VSX accept only `major.minor.patch` versions. To build everything without publishing, run the
workflow manually and enter a version.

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
