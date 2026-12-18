# Publishing

The [release workflow](.github/workflows/dotnet-publish.yml) uses the pinned shared Cake build component to validate tests, generate documentation and stage the library and symbols. The publish job uses the exact artifacts retained by the build job.

On NuGet.org, register a Trusted Publishing policy for owner oznetmaster, repository LgWebOsClient, workflow dotnet-publish.yml, and no environment. Scope it to the exact package ID LgWebOsClient with permission to create the package and publish new versions.

Keep the version in Directory.Build.props, the changelog and release notes in sync. Dispatch the release workflow from the default branch or push its matching vX.Y.Z tag.
