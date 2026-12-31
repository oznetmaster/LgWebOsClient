# Changelog

## [1.1.0](https://github.com/oznetmaster/LgWebOsClient/releases/tag/v1.1.0)

- Expose original power-state text and distinguish an unknown power state from a rejected power-state query.
- Expose the latest rejected request per endpoint and retain available volume or mute feedback when an audio fallback returns incomplete data or rejects the request.
- Complete the XML API documentation for the new feedback and diagnostic properties. Built and packaged from the reviewed source using the standard stable-release workflow.

See the [release notes](release-notes/v1.1.0.md).

## [1.1.0-standby.1](https://github.com/oznetmaster/LgWebOsClient/releases/tag/v1.1.0-standby.1)

- Expose the original power-state text and distinguish an unknown power state from a rejected power-state request.
- Expose endpoint rejections for diagnostics. Registration error text remains excluded.
- Retain partial audio feedback when the fallback endpoint supplies only one field or rejects the request.
- See the [release notes and binary provenance](release-notes/v1.1.0-standby.1.md).

## [1.0.2](https://github.com/oznetmaster/LgWebOsClient/releases/tag/v1.0.2)

First published library release. Complete XML documentation and repeatable packaging of the existing assembly identity. See the [release notes](release-notes/v1.0.2.md).

## 1.0.1 (unpublished)

Documentation corrections and source verification. The packaging preflight required the assembly identity to be declared.

## 1.0.0 (unpublished)

Initial source tag. The public release preflight required documentation corrections before publication.
