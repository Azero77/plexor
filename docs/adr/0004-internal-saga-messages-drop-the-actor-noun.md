# Internal saga messages drop the actor noun; hard rename

**Status:** accepted (2026-11-26)

## Context

`RemoveStudentRoleFromSagaConsumer.cs` carried a TODO to omit the "Student" keyword: an access
code can be issued to parents, teachers or anyone else, so the noun is wrong on the
Courses↔Identity wire. Ratified language in `GLOSSARY.md:17-19` approves "Student" and avoids
"user", and `Enrollment.StudentId` is a domain field. The user chose to rename only the
internal saga surface, not the glossary or domain fields. Nothing is deployed, so there are no
in-flight messages or mixed-version consumers to protect.

## Decision

Rename the Courses↔Identity saga commands, events, consumers and log text to drop the actor
noun entirely (e.g. `EnrollFromSagaCommand`, `AssignRoleFromSagaCommand`,
`RoleAssignedFromSagaEvent`, `RemoveRoleFromSagaConsumer`). Leave `GLOSSARY.md` and
`Enrollment.StudentId` unchanged — wire-internal message names are not domain glossary terms.
Use a hard rename with no old-name aliases: MassTransit derives URNs from CLR type names and
endpoints from the kebab-case formatter, so aliases would only be needed for a rolling deploy,
which does not apply while the app is in development.
