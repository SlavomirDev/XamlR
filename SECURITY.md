# Security policy

## Supported versions

XamlR is in early preview. Security fixes go into the latest released `0.x` version only.

## Reporting a vulnerability

Please do not open a public issue for a security problem. Report it privately through
[GitHub security advisories](../../security/advisories/new) for this repository.

Include the affected package and version, a description of the issue, and steps to reproduce it.
You should get a first response within a week. Once a fix is released, the advisory is published
with credit to the reporter unless you ask otherwise.

## Scope

XamlR treats everything the server sends as untrusted on the client (see the XAML sanitizer and
the action allow-lists in `XamlRClientOptions`). Reports about bypassing the sanitizer, running
device actions without a user gesture, session fixation, or authorization bypass on the server are
especially welcome.
