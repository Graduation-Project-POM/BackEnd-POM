# PMO Platform: Database Architecture and ERDs

SQL Server database managed by Entity Framework Core 9 (code first). The diagrams describe the model at migration `20261209181216_AddEmailOutbox`.

| Count | Value |
|---|---|
| Tables | 19 (plus EF's own `__EFMigrationsHistory`, not drawn) |
| Columns | 187 |
| Foreign keys / relationships | 26 |
| One-to-many | 24 (2 of them self-referencing) |
| One-to-zero-or-one | 2 (`Users`→`Students`, `Users`→`Trainers`) |
| Mandatory parent / optional parent | 19 / 7 |
| Many-to-many (through a junction table) | 4 |
| Delete rules | 13 cascade, 11 restrict, 2 no action |
| Unique indexes / check constraints | 13 / 14 |

## Files

| File | Contents | Print size |
|---|---|---|
| `PMO-Complete-ERD.*` | Every table, column, type, nullability and key | A2 portrait |
| `PMO-Academic-ERD.*` | 13 core entities and 22 relationships for the thesis: selected attributes, relationship verbs | A3 landscape |
| `modules/01` … `07` | One diagram per functional area | A4 |
| `PMO-ERD.dbml` | Full schema in DBML (works with dbdiagram.io) | |
| `tools/` | Scripts that regenerate all of the above | |

Each diagram comes as `.drawio` (editable), `.svg` and `.pdf` (vector) and `.png` (high resolution).

## Reading the notation

| Symbol at a line end | Meaning |
|---|---|
| two bars | exactly one (the foreign key is `NOT NULL`) |
| circle and bar | zero or one (nullable foreign key, or a unique child) |
| circle and crow's foot | zero or many |

`PK` primary key, `FK` enforced foreign key, `UK` unique, `UK1` part of a composite unique key, `*` filtered unique index, `LR` logical reference with no database constraint.

## Modules

### 1. Users, authentication and profiles
`Users` holds identity, credentials and role. A user has at most one `Students` row and at most one `Trainers` row (unique `UserId`).

- Roles are an enum in `Users.RoleID` (1 Admin, 2 Trainer, 3 Student). There is no roles table and no admin table.
- Account approval is a flag, `Students.IsAccepted` and `Trainers.IsAccepted`. There is no approvals table.
- The database does not require a profile row to exist for a given role; that rule is in the application.

### 2. Groups and memberships
`Groups` are training groups with an optional trainer. `GroupStudents` links groups and students (M:N, with `JoinDate`). `GroupContests` links groups and contests (M:N, with `AddDate`). Both pairs are unique. Groups are archived with `IsArchived` / `ArchivedAt`.

### 3. Contests and participation
`Contests` have an optional owning trainer.

**Participation** is derived: the participants of a contest are the distinct students with at least one submission for it in `ProblemStudents` (`Infrastructure/Services/ContestParticipants.cs`). The leaderboard is computed from the same rows. A student is eligible when they are accepted, active and in a group assigned to the contest.

**`ContestStudents` is a legacy table.** Direct enrolment returns HTTP 410, and its counters are not used as results. It is still read to list historical rows and to block deletion of users who have such rows, and the demo seeder still writes it.

`ContestProblem` is the pure join table between contests and problems; EF creates it implicitly, so it has no entity class.

- Contests are soft deleted (`IsDeleted`, `DeletedAt`).
- Stored `Status` matters only for cancellation; upcoming, running and ended are computed from `StartAt` and `EndAt` (`Core/Entities/ContestLifecycle.cs`).

### 4. Problems and versioning
There is no separate version table. A new version is another `Problems` row whose `OriginProblemId` points to the original, with `VersionNumber` 2 or higher. Check constraints keep originals at version 1 and forbid self-reference, and `(OriginProblemId, VersionNumber)` is unique.

### 5. Submissions, grading, feedback and discussion
- `ProblemStudents`: contest submissions. Grade and feedback are columns (`Score`, `Feedback`, `GradedAt`). Unique per contest, problem and student.
- `ProblemBankSubmissions`: practice submissions. Several attempts per student and problem are allowed.
- `ProblemComments`: discussion, with replies through `ParentCommentId`.

No database constraint ties a `ProblemStudents` (`ContestId`, `ProblemId`) pair to `ContestProblem`.

### 6. Account security, sessions and email
- `UserSessions`: one row per device session with a hashed refresh token.
- `UserTokens`: hashed single-use tokens (email verification, activation, password reset, email change).
- `EmailOutbox`: queued messages with retry and lease state. It has no foreign keys.
- `Users.RefreshToken*` columns are older than `UserSessions` and are still read by `AuthService`.

### 7. Media, gallery and settings
`Uploads` registers stored files, `Gallery` holds publishable media, `SystemSettings` is a key/value table.

## Logical references (no foreign key)

These columns hold another row's key, but the database does not enforce it, so no line is drawn.

| Column | Points to |
|---|---|
| `Gallery.AddedByUserId`, `Gallery.PublishedByUserId` | `Users.Id` |
| `Gallery.RefID` | depends on `RefType` |
| `Uploads.UploadedByUserId` | `Users.Id` |
| `SystemSettings.UpdatedByUserId` | `Users.Id` |
| `EmailOutbox.UserId` | `Users.Id` |
| `EmailOutbox.UserTokenId` | `UserTokens.Id` |

## Model, snapshot and migrations

Checked on 12 December 2026 by static analysis; no database was opened.

- The entity model, `AppDbContextModelSnapshot` and the latest migration's designer model have **no differences**.
- Replaying the operations of all 58 migrations gives the same tables, column types, nullability, keys, foreign keys, delete rules, indexes and check constraint names as the model. Schema changes made with raw SQL (`SyncGalleryColumns`, `ScopeContestSubmissionsAndArchiveContests`) were included by hand. This replay was a one-off check and is not part of `tools/`.
- One difference is expected between the model and a migrated database: `AddColumn` operations leave **default constraints** that the model does not declare. Derived from the migration operations:

| Table | Column = default |
|---|---|
| `Contests` | `Difficulty` = 2, `IsDeleted` = 0 |
| `Gallery` | `Category` = 0, `AddedByUserId` = 0, `IsPublished` = 0, `IsDeleted` = 0 |
| `Groups` | `IsArchived` = 0 |
| `ProblemBankSubmissions`, `ProblemStudents` | `IsPublished` = 1 |
| `Problems` | `IsBankProblem` = 0, `IsBankVisible` = 1, `IsDeleted` = 0, `Points` = 100, `SolvedCount` = 0 |
| `Students` | `IsAccepted` = 0, `TotalPoints` = 0 |
| `Trainers` | `IsAccepted` = 1 |
| `Users` | `PasswordHash`, `PasswordSalt` = empty; `EmailVerificationExempt`, `MustChangePassword` = 0 |

`Problems.VersionNumber` default 1 is declared in the model itself.

Minor observations, left unchanged:
- `Groups.TrainerId` uses no action, while the other trainer foreign keys use restrict.
- The `StudentId` index on `ProblemBankSubmissions` is already covered by the `(StudentId, ProblemId)` index.

## Editing and regenerating

**Edit by hand:** open a `.drawio` file at <https://app.diagrams.net> or in draw.io Desktop. Tables, rows and connectors are real shapes. Use File → Export as to produce new images.

**Regenerate after a schema change** (overwrites the diagrams and `PMO-ERD.dbml`, including hand edits):

```powershell
powershell -ExecutionPolicy Bypass -File docs\erd\tools\regenerate.ps1
```

Needs the .NET 9 SDK, Node.js and Google Chrome (or set `CHROME_PATH`). It builds in a temporary folder, restores NuGet and npm packages, and never opens a database connection.

- Check the line `drift=0 lastDrift=0`. A non-zero value means the entities changed without a migration.
- It ends by comparing the draw.io files with the SQL create script EF generates; expect `errors: 0`.
- A new table must be added to `MODULE_OF` and `MODULES` in `tools/gen.js`; the script stops until it is. The academic diagram is laid out by hand in `tools/academic.js`: entities, positions, line routes, verbs and the participation note are all there. It stops if a column or foreign key no longer matches the schema, so a new foreign key between its entities needs a new line.
- This README is written by hand; update its counts yourself.

The C# and `package.json` sources in `tools/` end in `.txt` so that the backend project does not compile or publish them.
