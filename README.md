# BrewForge — Backend

Recipe standardization and barista training for a specialty tea and coffee
chain. Capstone FA26SE311, Group Uni17T.

.NET 10 · ASP.NET Core Web API · EF Core 10 · PostgreSQL 16 · xUnit · Clean
Architecture (Domain / Application / Infrastructure / Api).

The project is built one vertical slice at a time, in the order of the team's
developer pack. Each slice is finished only when every business rule it names
is enforced in the domain layer and has a test proving the violation is
rejected.

## Status

| # | Slice | State |
|---|---|---|
| 1 | Master data and authorization | done |
| 2 | Structured recipe model, the three validators, the dependency graph | done |
| 3 | Review, approval and immutable release | done |
| 4 | Course generation and authored modules | done |
| 5 | Classes, sessions, attendance and eligibility | done |
| 6 | Assessment, retake limit and certification | done |
| 7 | Sales capture, POS import and aggregation | done |
| 8 | Pilot programs, the launch gate, the rollout decision | done |
| 9 | Impact analysis, change propagation, audit trail | done |
| 10 | Categories, branch quality audits, corrective actions | done (not in the developer pack: see migration 004) |
| 11 | Products, question bank, direct assignment, practical schedule, skill passport, settings, audit evidence | done (see migration 005) |

This repository is the backend only. The slice prompts also describe a React
frontend; it is not part of this repository.

## Run it

You need the .NET 10 SDK and PostgreSQL 16.

```bash
docker compose up -d
```

```bash
dotnet run --project src/BrewForge.Api
```

The API listens on `http://localhost:5113`. On its first start in the
Development environment it applies the scripts of `db/migrations` and seeds
the reference data. The OpenAPI document is at `/openapi/v1.json`. What changed
in the API, for the frontend, is in `docs/API_CHANGELOG.md`: a change to the API
adds an entry there in the same commit.

Without Docker, on Windows, `scripts/start-db.ps1` starts a portable
PostgreSQL 16 from `%LOCALAPPDATA%\BrewForge` with the same credentials, and
`scripts/dev-env.ps1` puts a per-user `dotnet` on the PATH of the current
shell. `scripts/reset-db.ps1` empties the local database.

### Staging (RF-05)

The API and PostgreSQL 16 in containers, the same way on every machine:

```bash
cp .env.staging.example .env.staging   # set DB_PASSWORD, JWT_SIGNING_KEY, SEED_PASSWORD
docker compose -f docker-compose.staging.yml --env-file .env.staging up -d --build
```

The API answers on `http://localhost:5180` (Swagger UI under `/swagger`), applies
`db/migrations` and seeds the demo data on start-up; the seed only inserts what is
missing. `scripts/staging-reset.ps1` (or `.sh`) rebuilds staging from an empty
database. The k6 scripts of `tests/perf` run against it.

### Seeded users

One user per role, plus a few more so that branch scoping and separation of
duty can be demonstrated. They all share the password in
`Seed:DefaultPassword` of `src/BrewForge.Api/appsettings.Development.json`.

| Username | Role | Branch |
|---|---|---|
| `admin` | ADMIN | — |
| `rdspec` | RD_SPECIALIST | — |
| `rdmanager`, `rdmanager2` | RD_MANAGER | — |
| `trainer` | TRAINER | — (the whole chain) |
| `trainer1` / `trainer2` | TRAINER | B01 / B02 (confined to it) |
| `auditor` | QUALITY_AUDITOR | — |
| `trainingmgr` | TRAINING_MANAGER | — |
| `branchmgr` / `branchmgr2` | BRANCH_MANAGER | B01 / B02 |
| `trainee`, `trainee2` / `trainee3`, `trainee4` | TRAINEE | B01 / B02 |

Also seeded: the induction course, with the seeded trainees and trainer
certified on it; a published PRODUCT course on `R07` (Cà phê sữa đá), the next
stage of every seeded trainee's learning path and already assigned to them, so
signing in as `trainee` shows a course to study; three branches, sixteen ingredients, seven equipment classes and
eleven recipes — nine released (`R01`–`R08`, `R10`), one validated and waiting
for review (`R09`), and one draft that deliberately fails all three validator
checks (`R99`) so the validation and repair screens have something to show.
The three drinks of origin EXISTING (`R05`, `R07`, `R08`) are on sale at every
branch since 1 January 2026, so sales can be entered and imported for them
straight away; `samples/pos-import-sample.csv` is a POS export for branch B01
with 20 good lines and 4 bad ones.

### AI drafting

`POST /recipe-versions/{id}/generate-draft` and the AI repair call the OpenAI
Structured Outputs endpoint with `docs/reference/recipe-draft.schema.json` as
the `json_schema` and `strict: true`. Configure `Llm:ApiKey` and `Llm:Model`
(environment variables `Llm__ApiKey`, `Llm__Model`). Without them the two
endpoints answer `422 LLM_NOT_CONFIGURED` and everything else works.

Any OpenAI-compatible provider works. One without Structured Outputs, such as
DeepSeek, takes `Llm:JsonMode = JsonObject`: it is asked for plain JSON with
the schema written into the system prompt, and the parser holds the answer to
the schema as always (BR-07). For DeepSeek:

```
Llm__BaseUrl=https://api.deepseek.com
Llm__Model=deepseek-chat
Llm__JsonMode=JsonObject
Llm__ApiKey=<your key>
```

## Test it

```bash
dotnet test
```

- `tests/BrewForge.Domain.Tests` — pure unit tests of the domain. No database.
- `tests/BrewForge.Api.Tests` — the real API hosted in-process against a real
  PostgreSQL 16. Each run creates its own database, applies the same migration
  as production, and drops the database afterwards, so the triggers and partial
  unique indexes that enforce business rules are exercised for real. The server
  is `localhost:5432` with the docker-compose credentials, or whatever
  `BREWFORGE_TEST_DB` points at. The language model is replaced by a scripted
  fake; no test reaches a real one.

## Layout

```
db/migrations/        The schema. Authoritative; EF Core never creates or alters tables. 001 is the developer pack's, the later scripts are ours.
docs/reference/       The JSON schema of the LLM call: the developer pack's, with the temperature and the pressure of a step added. The rest of the pack is not published here.
samples/              Demonstration files that are also test fixtures.
src/BrewForge.Domain          Entities, state machines, validators. No dependencies.
src/BrewForge.Application     Use cases, DTOs, ports (persistence, tokens, language model).
src/BrewForge.Infrastructure  EF Core mapping, Argon2id, JWT, OpenAI adapter, CSV and XLSX reader, seed.
src/BrewForge.Api             Controllers, authorization policies, the error envelope.
```

## Where each business rule is enforced

| Rule | Enforced in | Proved by |
|---|---|---|
| BR-01 released version is immutable | `RecipeVersion.EnsureMutable`; `BrewForgeDbContext.GuardReleasedVersions`; DB triggers | `RecipeReleaseTests.BR_01_*`, `ReleaseTests.BR_01_*` |
| BR-02 one released version per recipe | `RecipeRelease` (supersede, then seal); index `ux_recipe_one_released` | `RecipeReleaseTests.BR_02_*`, `ReleaseTests.BR_02_*` |
| BR-03 version numbers never reused | `RecipeRelease.AllocateVersionNo`; `UNIQUE (recipe_id, version_no)` | `RecipeReleaseTests.BR_03_*`, `ReleaseTests.BR_03_*` |
| BR-04 rollback creates a new version | `RecipeReleaseService.RollbackAsync` | `ReleaseTests.BR_04_*` |
| BR-05 an AI draft is only a draft | `RecipeVersion.CreateDraft`, state model | `RecipeVersionTests`, `AiDraftingTests`, `ReleaseTests.Draft_cannot_be_released_*` |
| BR-06 every LLM call is logged | `RecipeDraftingService.AskModelAsync` | `AiDraftingTests.Every_call_is_logged_*`, `Malformed_answer_twice_*` |
| BR-07 non-conforming answer retried once, then rejected | `RecipeDraftParser`, `RecipeDraftingService` | `RecipeDraftParserTests`, `AiDraftingTests` |
| BR-08 a partial pass is a failure | `ValidationReport.Passed`, `RecipeVersion.Submit` | `RecipeValidatorTests` |
| BR-09 dependency graph is acyclic | `StepDependencyGraph`, `OrderingCheck` | `StepDependencyGraphTests`, `OrderingCheckTests` |
| BR-10 dose within the equipment range, a temperature and a pressure included | `EquipmentCheck`, `UnitConverter` | `EquipmentCheckTests`, `UnitConverterTests`, `BrewingParameterTests.BR_10_*`, `BrewingParameterApiTests.BR_10_*` |
| BR-11 ingredient within its shelf life, and a leaf within the window it is brewed in | `IngredientCheck`, `Ingredient.SetBrewingWindow` | `IngredientCheckTests`, `BrewingParameterTests.BR_11_*`, `BrewingParameterApiTests.BR_11_*` |
| BR-12 approver is not the author | `RecipeVersion.EnsureReleasable`; DB check | `RecipeReleaseTests.BR_12_*`, `ReleaseTests.BR_12_*` |
| BR-16 master data is never deleted | no DELETE route; `INeverDeleted` guard in the DbContext | `MasterDataIsNeverDeletedTests`, `MasterDataTests` (domain) |
| BR-18 a course is bound to one version | `Course.RebuildOn` is the only way a binding moves; index `ux_course_one_per_version` | `CourseTests.BR_18_*`, `CourseApiTests.BR_18_*` |
| BR-19, BR-31 no submission with an empty module | `Course.Submit` | `CourseTests.BR_31_*`, `BR_19_*`, `CourseApiTests.BR_31_*` |
| BR-20 only a released version is a source | `Course.EnsureUsableAsSource` | `CourseTests.BR_20_*`, `CourseApiTests.BR_20_*` |
| BR-22 reference values are read at render time | `CourseRenderer`; generated lessons store no content | `CourseTests.BR_22_*`, `CourseApiTests.BR_22_*` |
| BR-29 exactly seven modules in fixed order | `CourseModuleGenerator.CreateModules`; DB unique and check constraints | `CourseTests.BR_29_*`, `CourseApiTests.Course_is_created_*` |
| BR-30 generated modules are not edited, authored modules are not regenerated | `CourseModule.EnsureAuthorable`, `CourseModuleGenerator.Generate` | `CourseTests.BR_30_*`, `CourseApiTests.BR_30_*` |
| BR-35 every quiz question is tagged with a module | `Quiz.AddQuestion` | `CourseTests.BR_35_*`, `CourseApiTests.BR_35_*` |
| BR-32 eligible only with all modules and enough attendance | `Enrollment.EvaluateEligibility`, `EnsureEligibleForAssessment`, `AttendanceSummary` | `TrainingTests.BR_32_*`, `TrainingApiTests.BR_32_*` |
| BR-34 a trainer must be certified on the bound version | `TrainingClass.AddSession` | `TrainingTests.BR_34_*`, `TrainingApiTests.BR_34_*` |
| BR-33 the retake limit locks the enrolment | `Enrollment.AttemptQuiz`, `RetakesLeft` | `AssessmentTests.BR_33_*`, `AssessmentApiTests.BR_33_*` |
| BR-14 a trainee never evaluates themselves | `Enrollment.EvaluatePractical` (403) | `AssessmentTests.BR_14_*`, `AssessmentApiTests.BR_14_*` |
| BR-17 no automated assessment of movement | `PracticalEvaluation` holds a pass flag per checklist item, set by a person, and the recording that person watched | `AssessmentTests.BR_17_*` |
| A practical evaluation needs its recording, uploaded by the trainer who ran the practical | `Enrollment.EnsureAcceptsPracticalVideo`, `AddPracticalVideo`, `EvaluatePractical`; `ux_praceval_video`, check `practical_evaluation_video_required` | `AssessmentTests.Practical_evaluation_is_refused_without_*`, `Recording_*`, `BR_14_a_trainee_can_never_upload_*`, `PracticalVideoApiTests` |
| BR-21 certificate only when modules, quiz and practical all pass | `Enrollment.TryCertify`, the only producer of a `Certificate`; no POST, PUT or DELETE route | `AssessmentTests.BR_21_*`, `A_certificate_cannot_be_created_any_other_way`, `AssessmentApiTests.BR_21_*`, `A_certificate_cannot_be_created_changed_or_deleted_through_the_api` |
| BR-13 a certificate is bound to a recipe version | `Enrollment.TryCertify`, `Certificate.Certifies` | `AssessmentTests.BR_13_*`, `AssessmentApiTests.BR_13_*` |
| Certified staff are recounted when a certificate is issued | `LaunchReadinessService`, `BranchLaunchStatus.RecomputeCoverage` | `AssessmentApiTests.Issuing_a_certificate_recounts_*` |
| BR-24 a sale belongs to the version live at the branch that day | `SalesRecord.Record`, `BranchLaunchStatus.VersionSoldOn`; the request has no version field | `SalesTests.BR_24_*`, `SalesApiTests.BR_24_*`, `PosImportApiTests.BR_24_*` |
| BR-25 one sales record per drink, branch and day | `SalesBook`; `SalesRecord.ReplaceFromImport`; `UNIQUE (branch_id, recipe_id, trading_date)` | `SalesTests.BR_25_*`, `SalesApiTests.BR_25_*`, `PosImportApiTests.BR_25_*` |
| A POS line is accepted whole or rejected with one reason | `PosImportLine.Parse`, `PosImportService` | `SalesTests` (layout, quantity, date), `PosImportApiTests.Sample_file_*`, `Every_kind_of_bad_line_*` |
| BR-23 PREPARING never goes straight to LIVE | `BranchLaunchStatus.GoLive`, `OpenForSale`, `RecomputeCoverage`; `PilotProgram.GoLive` counts the certified staff at that moment | `PilotTests.BR_23_*`, `PilotApiTests.BR_23_*`, `Readiness_checker_*`, `Rollout_plans_*` |
| BR-26 criteria are read-only once the pilot runs | `PilotProgram.EnsureEditable`, `Update` | `PilotTests.BR_26_*`, `PilotApiTests.BR_26_*` |
| BR-27 a decision only on an ENDED pilot, with the figures of that moment | `PilotProgram.Decide`; `LaunchDecision` has no mutators; `UNIQUE (pilot_program_id)` | `PilotTests.BR_27_*`, `PilotApiTests.BR_27_*` |
| BR-28 one DRAFT or RUNNING pilot per version, which cannot be superseded meanwhile | `PilotProgram.Create`, `RecipeRelease.Prepare`; index `ux_pilot_active_version` | `PilotTests.BR_28_*`, `PilotApiTests.BR_28_*` |
| BR-36 an existing drink is LIVE without a pilot, coverage not met and not blocked | `BranchLaunchStatus.LiveForExistingRecipe`, `LaunchReadinessService.GoLiveWithoutPilotAsync`, `OpenExistingDrinksAtAsync` (a branch that opens or reopens later), `PilotProgram.Create` | `PilotTests.BR_36_*`, `PilotApiTests.BR_36_*` |
| A pilot ends by the calendar, whether or not anybody looks at it | `PilotEndScheduler`, `PilotService.EndDueAsync` | `PilotApiTests.Pilot_is_ended_by_the_scheduler_*`, `Pilot_ends_by_the_calendar_*` |
| A branch with missing trading days is incomplete, not scored | `PilotEvaluator` | `PilotTests.Branch_with_missing_trading_days_*`, `PilotApiTests.Branch_with_missing_trading_days_*` |
| BR-15 propagation flags and never deletes | `ImpactRun.Commit`, `Course.MarkOutOfDate`, `Certificate.FlagForRecertification`; `INeverDeleted` guard | `ImpactTests.BR_15_*`, `ImpactApiTests.BR_15_*`, `Releasing_a_new_version_*` |
| A what-if writes nothing but uncommitted `change_impact` rows | `ImpactAnalysisService.AnalyzeAsync` (no audit entry, nothing tracked) | `ImpactTests.What_if_*`, `ImpactApiTests.What_if_leaves_the_database_unchanged_*` (row count of every table) |
| The affected set is complete at commit | `ImpactRun.Resume`, `DependencyGraph` | `ImpactTests.Commit_takes_in_*`, `ImpactApiTests.Commit_takes_in_*` |
| A module markedly below the others is highlighted | `CourseEffectiveness.PerModule` | `ImpactTests.First_attempt_pass_rate_*`, `AuditApiTests.Course_effectiveness_*` |
| Enrolment state model | `Enrollment` transition table | `TrainingTests.Enrolment_state_model_*`, `Transition_that_is_not_in_the_table_*` |
| A regulation change spares enrolments in flight | `TrainingRegulation.Resolve`, `EnsureNotRetroactive` | `TrainingTests.Enrolment_keeps_the_rule_*`, `TrainingApiTests.Regulation_change_*` |
| A course built from no recipe is certified through a checklist of its TECHNIQUE lessons | `Course.PracticalChecklist`, `Enrollment.EvaluatePractical` | `CourseWithoutRecipeApiTests` |
| A notification is queued with the change and delivered by e-mail and Web Push, each channel once | `NotificationExtensions.Notify`, `Notification.RecordAttempt`, `NotificationService.DispatchPendingAsync`, `WebPushEncryption` | `NotificationApiTests`, `WebPushTests` |
| BR-37 a branch audit is never changed or deleted; a corrective action goes OPEN, IN_PROGRESS, CLOSED and a closed one is final | `BranchAudit` has no mutators; `CorrectiveAction.Start`, `Close`; `INeverDeleted` guard; no PUT or DELETE route | `BranchAuditApiTests` |
| BR-38 a branch is audited against a released version only; score and verdict are computed, not sent | `QualityAuditService.CreateAsync`, `BranchAudit.Record` | `BranchAuditApiTests` |
| BR-39 a practical is scheduled after the quiz is passed, one open appointment per enrolment, in the future | `PracticalSchedule.Create`, `Reschedule`; index `ux_practical_schedule_open` | `SupportApiTests.Practical_is_scheduled_*` |
| Two versions of a recipe are compared step by step | `RecipeVersionDiff.Between` | `RecipeVersionDiffTests`, `RecertificationApiTests.Two_versions_*` |
| A recertification course teaches what changed, to staff certified before, and its certificate replaces the flagged one | `Course.WhatToRelearn`, `CourseModuleGenerator.Generate`, `TrainingClassService.OnlyCertifiedBeforeAsync`, `Enrollment.TryCertify` | `RecertificationCourseTests`, `AssessmentTests.Certificate_on_a_newer_version_*`, `RecertificationApiTests` |
| A course is not assigned to somebody who has not passed its prerequisite (none is seeded: PRODUCT no longer waits for INDUCTION) | `LearningPathService.OnlyWithPrerequisiteAsync`, `MissingPrerequisiteAsync` | `LearningPathApiTests.Course_is_not_opened_*` |
| New staff are put on their path, moved on when they pass a stage, and reminded of due dates | `LearningPathService.AssignOpenStagesAsync`, `RemindAsync`; `TrainingReminderScheduler` | `LearningPathApiTests` |
| A document of an existing drink is transcribed, each step held to the passage it quotes | `RecipeExtractSchema`, `SourceGrounding`, `RecipeExtractionParser`, `RecipeDraftingService.ExtractAsync` | `DocumentExtractionUnitTests`, `DocumentExtractionApiTests` |
| A variant is content of its version and must pass like it | `RecipeVariant.Apply`, `RecipeVersion.ReplaceVariants`, `AsServed`, `RecipeValidator.Validate`; triggers on `recipe_variant` | `RecipeVariantTests`, `RecipeVariantApiTests` |
| A picture of a lesson is a picture by its content, and goes only where the trainer writes | `LessonMedia.Format`, `CourseModule.EnsureAcceptsMedia`, `Course.AddLessonMedia` | `LessonMediaTests`, `LessonMediaApiTests` |
| A quiz with a draw gives each attempt so many questions of every module, and marks it against those | `Quiz.DrawFor`, `QuestionsPerAttempt`, `Enrollment.AttemptQuiz`, `NextAttemptNo` | `QuestionDrawTests`, `QuestionDrawApiTests` |
| Feedback on how a drink is made comes from staff certified on it; a customer's comes from a branch that sells it | `RecipeFeedback.FromStaff`, `FromCustomer`, `RecipeFeedbackService.SubmitAsync` | `RecipeFeedbackTests`, `RecipeFeedbackApiTests.Staff_*`, `Customer_*`, `Branch_*` |
| A remark is reviewed once, and addressed only by a later version of the same drink | `RecipeFeedback.Accept`, `Reject`, `MarkAddressed` | `RecipeFeedbackTests`, `RecipeFeedbackApiTests.Research_*`, `Accepted_remark_*` |
| An accepted staff remark is read in the course of the drink until a version of the recipe says it | `RecipeFeedback.IsFieldNoteFor`, `CourseRenderer.FieldNotesAsync` (rendered, never stored) | `RecipeFeedbackTests.*field_note*`, `CourseFieldNotesApiTests` |
| Authorization matrix | policies per role; branch query filters | `AuthorizationMatrixTests`, `BranchScopeTests` |
| Append-only audit trail | `AuditLog` has no mutators; DbContext guard; DB trigger | `AuditTrailTests` |

`AuthorizationMatrixTests` fails when an endpoint exists that is not in
`AuthorizationMatrix.cs`, so an endpoint cannot be added without deciding who
may reach it.

## Beyond the role analysis of the developer pack

`GET/POST/PUT /categories` (+ `/{id}/deactivate`) keep the four lists the
Administrator maintains: DRINK, INGREDIENT, TRAINING, EQUIPMENT; unique per
kind and code, deactivated and never deleted, readable by every role. They are
reference data only: recipes and ingredients still use their own fixed columns.

`POST /branch-audits` (QUALITY_AUDITOR) records a visit to a branch against
the released version of a drink, with a checklist of items (`criterion`,
`expected`, `actual`, `passed`, `critical`, `comment`, `evidenceUrl`). The
score is the share of passed items; the audit PASSES at 90 or more with no
failed critical item, otherwise FAILS. A failed audit raises one corrective
action in the same call (`retrainingRequired`, `employeeIds` of active staff of
that branch, `dueDate`) and notifies the branch managers and the named staff.
`GET /branch-audits/summary` is the auditor dashboard (audits, passed, failed,
open actions, lowest compliance branch). Corrective actions are started by the
branch manager or the auditor and closed by the auditor. A branch manager sees
only the audits and actions of their own branch.

### Slice 11 (migration 005)

- `/products` (R&D specialist writes, everyone reads): a drink as sold, in an active DRINK category, pointing at a
  recipe. Its current recipe and its current SOP are the same thing here - the released version of that recipe
  (`currentVersionId`, `currentVersionNo`). Deactivated, never deleted.
- `/question-bank` (trainer): SINGLE_CHOICE, MULTIPLE_CHOICE and TRUE_FALSE questions kept apart from any quiz;
  filter by course or by SOP version. `POST /question-bank/{id}/add-to-course/{courseId}` copies one into the quiz
  on the module it tests (BR-35). A quiz grades one right answer, so a MULTIPLE_CHOICE question cannot be copied
  (409). Deleting a bank question leaves the copies already in quizzes.
- `POST /assignments` (trainer, training manager): `{ courseId, branchId, employeeIds | allTrainees, deadline, reason }`
  creates ordinary enrolments outside any class; those who already hold an open enrolment are listed in
  `alreadyEnrolled`. `GET /assignments` derives ASSIGNED, IN_PROGRESS, THEORY_COMPLETED, QUIZ_PASSED,
  PRACTICAL_PENDING (a practical is booked or was failed), COMPLETED (a certificate stands) and OVERDUE (past the
  deadline), plus LOCKED and CLOSED. A person holding a certificate has a PASSED enrolment, which the unique index
  `ux_enrollment_active` keeps: retraining such a person needs a course of another type (RECERTIFICATION).
- `/enrollments/{id}/practical-schedules`, `/practical-schedules` (trainer's agenda): when and where a practical
  takes place. The trainee is notified and reads their own.
- `GET /me/skills` (Skill Passport: CERTIFIED, NEEDS_RECERT, TRAINING, NOT_CERTIFIED per published product course)
  and `GET /dashboards/employees` (certified out of required, in training, overdue, READY/TRAINING/NOT_READY).
- `GET /settings`, `PUT /settings/{key}` (admin): `company.name` and `audit.pass_mark`; the audit pass mark is read
  from here. The keys are fixed by migration; there is no create or delete.
- `POST /branch-audits/evidence` (auditor, JPG/PNG/WEBP up to 5 MB) returns the URL for an item's `evidenceUrl`;
  `GET /branch-audits/evidence/{key}` serves it. `POST /corrective-actions/{id}/assign-retraining` enrols the staff
  named on the action on the course given.

## Decisions the developer pack left open

These are the places where the pack was silent, or where the schema has no
column for what a slice asks. The pack's schema (`001`) was not changed for any
of them; what the team decided to add afterwards is in later scripts, listed
under "Beyond the developer pack" below.

**Refresh tokens.** The schema has no table for them. A refresh token is a
signed JWT with its own audience and a random id; revoking one writes an
`audit_log` entry (`entity_type = 'RefreshToken'`), and a token is revoked
exactly when such an entry exists. Every refresh rotates the token.

**AI repair count.** The slice asks to "count them on the draft", and
`recipe_version` has no counter. The count is the number of `AI_REPAIR` audit
entries of the version, which cannot be reset because the log is append-only.

**The equipment check and units.** A step is range-checked on the quantities
whose unit has the dimension of the machine's dosing unit. Water in millilitres
on a brewer dosed in grams of leaf is not a dose of that machine. A class dosed
in `sec` checks the step's duration. A class dosed in `degC` or `bar`
checks the temperature or the pressure the step states, which the pack's schema
had no column for and migration 004 added; see "Brewing parameters" under
"Beyond the developer pack". There is no density table: grams never become
millilitres.

**Shelf life.** The window of an ingredient runs from the start of the first
step that uses it to the end of the last step, summed in step order.

**Version numbers.** A draft takes the next free number when it is created. If
drafts are released out of order, the one released later takes the next free
number at release, so released numbers only go up.

**Review and the state model.** The slice says an edit in review puts the
version back to DRAFT; the data dictionary has no VALIDATED → DRAFT transition.
An edit goes VALIDATED → REJECTED → DRAFT, both of which exist. The reviewer
becomes the author on record, so BR-12 keeps them from releasing their own edit.

**A release that fails re-validation** answers `409 MSG-E08` and moves the
version to REJECTED with the failed run stored, so the specialist can repair it.

**`GET /branches`** is open to every authenticated role, not only ADMIN as the
contract table says: scheduling a class, setting up a pilot and entering sales
all need to name a branch. A BRANCH_MANAGER or TRAINEE sees only their own
branch, through the persistence query filter.

**Model answers that invent an ingredient code** are treated as non-conforming
(BR-07), because such a draft cannot be stored at all.

**The practical checklist.** The schema has no table for it. Its items are the
gate lessons of the TECHNIQUE module, each linked to a step of the bound
version; by default one per step that has a technique gate.
`PUT /courses/{id}/practical-checklist` chooses which steps are on it. A course
that is built from no recipe version (INDUCTION, for instance) has no steps:
its checklist is every lesson of the TECHNIQUE module, which the trainer writes
there, in lesson order. Such an item has `recipeStepId: null` in
`practicalChecklist` and is marked by `lessonId` in the evaluation instead of
`recipeStepId`. The certificate that follows is bound to no version.

**Durations of generated modules** are estimated from the recipe (step
durations, number of ingredients and machines), because a generated module
cannot be edited (BR-30) and every module needs a duration (BR-31).

**A course needs at least one quiz question to be submitted.** Without one no
trainee could ever be certified on it (BR-21), so submission is refused.

**Which regulation applies to an enrolment.** The schema keeps no copy of the
rules on the enrolment, so they are resolved by date: the regulation for the
course type most recently in force on the day the enrolment was created. To
keep that stable, a regulation may not take effect on or before the day of an
existing enrolment of that type (`409 REGULATION_RETROACTIVE`); a rule is
changed by adding a regulation that takes effect later.

**Attendance.** A session counts once it exists; an EXCUSED session is left out
of the count; a session not yet recorded counts as not attended. A trainee is
flagged as soon as the remaining sessions can no longer reach the minimum.

**ELIGIBLE is re-checked at the gate.** The state model has no way back from
ELIGIBLE, but attendance can be corrected afterwards, so the assessment gate
runs the eligibility check again instead of trusting the state alone.

**Who is in a class.** `POST /training-classes/{id}/open` enrols every active
trainee of the class's branch, or the users named in an optional
`{ traineeIds }`. A trainer may be named: that is how a trainer becomes
certified on a version before teaching it (BR-34), which is also why the
"TRAINEE (own)" endpoints of the contract admit a TRAINER acting on their own
enrolment.

**Who issued a certificate.** Nobody does by hand (BR-21), so a certificate
reads `issuedBy: "SYSTEM"`. Who decided it is the trainer who passed the
practical: `assessedById` and `assessedByName`, with the `enrollmentId` it was
earned through. They are read from the practical evaluations, not stored on
the certificate, so the schema is unchanged.

**Enrolment close and reset** (`POST /enrollments/{id}/close`, `/reset`) are
not in the contract table. The state model gives both to the Training Manager
and names no endpoint, so these two were added.

**Notifications** are recorded as `NOTIFY` entries of the audit log against
the user they are for. The pack's schema has no notification table; since
migration 003 they are also queued and delivered by e-mail and Web Push, as
described under "Beyond the developer pack".

**Prerequisites** of a regulation are reported by `GET /training-needs`, and
enforced when a course is assigned: see "The learning path" under "Beyond the
developer pack".

**The quiz as the learner sees it.** `GET /enrollments/{id}/quiz` is not in the
contract table; the quiz screen needs the questions, and the trainer's
`GET /courses/{id}/quiz/questions` carries the answers. It serves questions and
options only, behind the same eligibility gate as the attempt.

**Retakes.** `max_retakes` counts attempts after the first: with two retakes
the third failure locks the enrolment. A failed attempt resets the modules in
which a question was answered wrongly, so the gate (BR-32) stays closed until
they are studied again. `quiz_attempt` has no cycle column, so a reset by the
Training Manager restarts the enrolment as of that moment (`enrolled_at`, the
due date and the regulation in force); attempts made before it stay in the
history and no longer count against the limit.

**The practical verdict that counts** is the latest one. The marks must cover
the checklist exactly: an item left out is not an item passed.

**Re-certification on the same version** renews the existing certificate
instead of adding a second row for the same user, course and version. A
certificate earned on a newer version supersedes the older one, which is kept.

**A course that is OUT_OF_DATE** refuses the quiz (`409 MSG-W05`) and the
practical (`409 MSG-W02`), both with rule BR-15: nobody is assessed against a
recipe version that has been superseded.

**`GET /dashboards/training-progress`** returns one row per branch and course:
learners by enrolment state, overdue, and staff holding a valid certificate or
one that needs re-certification.

**Trading days** are calendar days in Vietnam (UTC+7): `live_since` is an
instant, a sale has a date, and the two are compared on that calendar.

**The version a sale belongs to.** `branch_launch_status` keeps only the
present version and status. A withdrawal and a move of a branch to another
version are therefore read back from their audit entries (`WITHDRAW`,
`MOVE_VERSION`), so that a day entered or imported late is attached to the
version the branch sold on that day, and a withdrawn drink still accepts the
days of its live period and none after it.

**Duplicate day in an import.** The slice asks for a per-row "duplicate day"
error and for a re-import to replace. Both hold: a day that appears twice in
one file is rejected on its second line (`MSG-E23`), because the import cannot
know which line is right; a day that is already stored, from an earlier import
or from manual entry, is replaced, and the old figure goes to the audit log as
`REPLACE_SALES`. Entering a second record for a day by hand is `409 BR-25`;
the count is corrected with `PUT /sales/{id}`.

**Reasons a POS line is rejected** beyond the three codes of the contract
(`MSG-E21` unknown drink, `MSG-E22` not live, `MSG-E23` duplicate day) have
codes of their own, since the message list has none: `IMPORT_INVALID_QUANTITY`,
`IMPORT_INVALID_DATE`, `IMPORT_UNKNOWN_BRANCH`, `IMPORT_BRANCH_NOT_PERMITTED`
(a branch manager imports for their own branch) and `IMPORT_MISSING_VALUE`. A
file that is not in the layout at all is refused whole with `400 IMPORT_LAYOUT`.

**Import jobs.** The schema has no table for them. The result of an import is
the payload of its `POS_IMPORT` audit entry, the job id is that entry's entity
id in hexadecimal, and the `Idempotency-Key` is looked up among the caller's
own imports. Files are read up to 5 MB and 20 000 lines; XLSX is read without
a spreadsheet library (first sheet, shared and inline strings, date cells).

**`GET /sales/drinks`** is not in the contract table: it lists the drinks on
sale at a branch on a day, which the entry screen needs for its drink list.

**`GET /sales/aggregate`** also takes `groupBy=day`, `recipeId` (every version
of the drink), `branchId`, `from`, `to` and `controlRecipeId`. Trading days
are counted per branch, so cups per day is always cups per day per branch. The
control drink is counted on the branches and days the drink itself traded.

**`GET /dashboards/branch-performance`** returns one row per branch and drink
that has a launch status, with the sales of the period (the last four weeks
unless `from` and `to` say otherwise) beside the coverage figures.

**When a pilot ends.** RUNNING to ENDED belongs to the calendar: a pilot ends
the day after its `end_date`. A background service of the API makes the
transition every `Scheduler:PilotEndIntervalMinutes` (15 by default; 0 turns
it off) and audits it as `END` with no user, a system action. The same
transition is also made the first time anything looks at pilots after that day
(a pilot endpoint, or a release, which needs to know for BR-28), so nothing
waits for the next run.

**The gate and two records of it.** `branch_launch_status` says what a branch
sells; `pilot_branch` says how far a branch is through the gate of one pilot.
Starting a pilot plans the drink at its branches (PREPARING, or READY at once
where enough staff are already certified). `go-live` counts the certified
staff at that moment rather than trusting a stored READY, and READY falls back
to PREPARING if coverage is lost before the branch opens. A branch that sells
an earlier version of the drink moves to the pilot's version through the same
gate, and that move is recorded for BR-24.

**Planning a drink again.** The data dictionary has no transition out of
WITHDRAWN, and a branch has one row per drink. A later pilot or a rollout at a
branch where the drink was withdrawn, or never got through the gate, plans the
same row again from PREPARING.

**Pilots are for drinks being launched.** A pilot for a recipe of origin
EXISTING is refused with `409 BR-36`. Such a drink is LIVE at every active
branch the moment a version of it is released, with `coverage_met` counted and
normally false, and a later version replaces the earlier one at the branches
that sell it. A branch created afterwards sells every active existing drink
from its first day, on the version released at that moment. A closed branch is
passed over by a release; when it reopens it moves to the versions sold now
(recorded as `MOVE_VERSION` for BR-24) and takes on the existing drinks
released meanwhile. A drink withdrawn at a branch stays withdrawn there.

**Evaluation.** A branch is expected to have a sales record for every day from
the day it went live (or the pilot's first day) to the pilot's last; a day
with nothing sold is recorded as 0 cups. A branch short of that is INCOMPLETE
and left out of the scoring, and `coverageComplete` is false. ABSOLUTE is cups
per day per branch over the scored branches; RELATIVE counts the control drink
on the same branches and days; RETENTION compares cups per day per branch of
the two halves of the period (the first half has the extra day of an odd
period, and growth is a negative drop). A criterion that cannot be computed is
INCOMPLETE, and so is the pilot if no branch can be scored. A running pilot
is evaluated up to today.

**The decision.** `evaluated_json` holds the whole evaluation as it stood.
ROLLOUT plans the drink at every other active branch, each of which then goes
live through the same `go-live` endpoint and the same gate; DISCONTINUE
withdraws it from the pilot branches; REVISE changes nothing at the branches.
A note sent with the decision is kept in its audit entry.

**Pilot endpoints beyond the contract table:** `POST /pilots/{id}/cancel` and
`POST /branch-launch-status/{id}/withdraw`. The state models give both
transitions to the R&D Manager and name no endpoint. The pilot body carries
its criteria as `criteria: [ ... ]`; they are stored as `{ "criteria": [...] }`.

**Training needs from a branch shortfall** list the active trainees of a
branch whose coverage of a drink is not met and who hold no valid certificate
on the version bound there, against the published course of that version.

**What an impact analysis starts from.** `entityType` is `Ingredient`,
`StandardEquipment` or `RecipeVersion`. The graph reaches the versions that
have been in production (RELEASED or SUPERSEDED) and use the trigger; a draft
is re-validated when it is released and nothing was built on it. Of what is
bound to those versions, a course is affected while PUBLISHED, a certificate
while VALID, a branch while the version is LIVE there.

**What-if and commit.** `impact_type` has three values, so a run stores rows
for courses, certificates and branches only; the affected versions are derived
from the trigger. A what-if writes those rows and nothing else, not even an
audit entry, and a run that affects nothing leaves no rows and so cannot be
read back. Committing computes the affected set again at that moment and adds
rows for whatever became affected since, so that a certificate issued after
the what-if is not left valid. A run is committed once
(`409 IMPACT_ALREADY_COMMITTED`). Live branches are reported and not changed;
their certified staff are recounted, so `coverage_met` may fall to false.

**Propagation on release.** Releasing a version that supersedes another runs
the same analysis for the superseded version and commits it at once, as the
state models require: its published course becomes OUT_OF_DATE and the
certificates bound to it NEEDS_RECERT, with notices to the certificate holders
and to the trainer who built the course. The trainer then rebuilds the course
with `POST /courses/{id}/rebuild`, which is not in the contract table.

**A course needs a practical checklist to be submitted.** Like the quiz
without questions, a course whose checklist is empty could never certify
anyone (BR-21), so submission is refused; the trainer puts at least one step
on it with `PUT /courses/{id}/practical-checklist`, or, on a course built from
no recipe, writes at least one lesson of the TECHNIQUE module.

**The audit log endpoint** filters by entity, action, actor, the branch of the
actor and a period in whole UTC days. Entries the system keeps in the log for
want of a table (notifications, import jobs, token revocations) are part of it.

**The trace** follows a recipe version; `Course`, `Certificate` and `Recipe`
are accepted as starting points and lead to their version. It lists everyone
ever certified on the version, whatever the status of the certificate now.

**The compliance report** has one line per certificate ever issued, narrowed
by day of issue, branch, course or version. CSV is UTF-8 with a byte order
mark; a text cell that begins like a formula is written with a leading
apostrophe. XLSX is written without a spreadsheet library, with text as inline
strings. Every export is recorded as `EXPORT_COMPLIANCE`.

**Course effectiveness.** A module is passed on an attempt when all of its
questions were answered correctly; the rate is over the first attempt of each
enrolment. A module is highlighted when its rate lies at least 20 points below
the average of the other modules. On-time completion is judged for enrolments
that were passed or whose due date has gone by. Sales are the cups of the
bound version at the branches where at least one enrolment was passed.

## Beyond the developer pack

Decided by the team after the pack was written. The pack's own files are
unchanged; these are additions.

**Migrations after 001.** Every script after `001_initial_schema.sql` is
written so that it can be applied again. The API applies them on each start,
so a database created earlier catches up, and Docker applies them once to an
empty volume. The data dictionary of the pack describes 001 only.

**The recording of a practical** (`002_practical_video.sql`: table
`practical_video`, column `practical_evaluation.practical_video_id`). Every
practical evaluation is judged from a video of the practical, and cannot be
recorded without one (`409 PRACTICAL_VIDEO`). The flow is two requests:
`POST /enrollments/{id}/practical-videos` (multipart, field `file`; .mp4, .mov
or .webm, at most 200 MB) answers `201` with the id of the recording, and
`POST /enrollments/{id}/practical-evaluation` names it as `practicalVideoId`.

- It is uploaded by the trainer who runs the practical: the one who opened the
  class of the enrolment or teaches one of its sessions (`403 PRACTICAL_VIDEO`
  for any other trainer). An enrolment that belongs to no class has no such
  person, so any trainer may. Never the trainee, whatever their role
  (`403 BR-14`).
- The evaluation is recorded by the trainer who uploaded the recording, and
  one recording is the evidence of one evaluation: a second try of the
  practical needs its own.
- It can be uploaded while the practical is open, that is, while the enrolment
  is ELIGIBLE and the course PUBLISHED. A recording made before the enrolment
  was reset does not count afterwards.
- `GET /enrollments/{id}/practical-videos` lists the recordings of an
  enrolment with the evaluation each was used for, and
  `GET /practical-videos/{id}` serves one, with range requests. The trainee
  sees their own; trainers, the training manager and the quality auditor see
  any. Nothing looks at the content: it is evidence for a person (BR-17).
- Files are kept on the disk of the server under `Storage:PracticalVideoRoot`
  (`storage/practical-videos` by default), behind `IPracticalVideoStorage`, so
  that an object store can replace the disk once the team has chosen a host.
  The type is taken from the file name; the SHA-256 of the content is stored
  with the row.

**Notifications that are delivered** (`003_notifications.sql`: tables
`notification` and `push_subscription`). Every notification is delivered on
two channels, e-mail and Web Push. `db.Notify(...)` writes the `NOTIFY` audit
entry and queues a `notification` row in the transaction of the change it
reports. A background service of the API sends what is queued every
`Scheduler:NotificationIntervalSeconds` (30 by default; 0 turns it off), so a
mail server that is slow or down never holds up the request that caused the
notification.

- Each channel has its own status on the row: `PENDING`, `SENT`, `FAILED` or
  `SKIPPED`. A channel that is not configured, a user who is no longer active,
  or a user with no browser subscribed is `SKIPPED`, not failed. A failure is
  tried again on the next run and given up after five attempts; a channel that
  was already sent is not sent again because the other one failed.
- **E-mail** is plain text through SMTP: `Email:From`, `Email:Host`,
  `Email:Port`, `Email:Username`, `Email:Password`, `Email:EnableSsl`. With
  `Email:PickupDirectory` set, each message is written to that folder as an
  .eml file instead, which is enough for a demonstration without a mail server.
- **Web Push** needs a VAPID key pair: `WebPush:Subject` (a `mailto:` address),
  `WebPush:PublicKey` and `WebPush:PrivateKey` in base64url, as printed by
  `npx web-push generate-vapid-keys`. The message is encrypted for the browser
  (RFC 8291, checked against the example of the RFC) and signed with the key
  (RFC 8292) by the code here; no push library and no account with a push
  provider is involved. The payload is `{ "title", "body" }`, for the service
  worker of the frontend to show.
- A browser subscribes with `GET /push/config` (`{ enabled, publicKey }`; the
  key is the `applicationServerKey`) and `POST /me/push-subscriptions`, whose
  body is the JSON of the browser's `PushSubscription`
  (`{ endpoint, keys: { p256dh, auth } }`). `GET /me/push-subscriptions` lists
  the caller's browsers and `DELETE /me/push-subscriptions?endpoint=` forgets
  one. A browser belongs to whoever subscribed it last. One that its push
  service no longer knows (404 or 410) is forgotten on the spot.
- Without the settings above, both channels are skipped and everything else
  works, as with the language model.
- Two instances of the API would both send: run the dispatcher in one.

**Brewing parameters** (`007_brewing_parameters.sql`: `recipe_step.temperature_c`
and `pressure_bar`, `ingredient.brew_temp_min_c` and `brew_temp_max_c`). In the
pack a temperature exists only as the free text of a technique gate ("Water at
90 C"), which a trainer reads and no check can. For a tea chain that figure is
the recipe.

- A step may state `temperatureC` (0 to 100, one decimal) and `pressureBar`
  (above 0, at most 20). Most steps state neither. The released versions that
  were there before keep NULL, and their content hash is unchanged: the two
  figures enter the hash only where a step states one.
- **BR-10, completed.** A step on an equipment class dosed in `degC` must state
  its temperature, and one on a class dosed in `bar` its pressure, within the
  range of the class. Untold, it is a violation: a kettle that is not told its
  setting is not left unchecked.
- **BR-11, extended.** An ingredient may have a brewing window, the range of
  water temperature the leaf is brewed at (`brewTempMinC`, `brewTempMaxC` on
  the ingredient; both or neither). A step that uses the leaf and states its
  temperature is held to the window. A step that states none is not, so the
  recipes written before are not made invalid by a leaf gaining a window.
- The language model is told the window of each leaf and may answer with both
  figures: `recipe-draft.schema.json` gained `temperatureC` and `pressureBar`,
  both optional. This is the one file of the pack that was changed. The schema
  of an extraction is derived from it and gained them with it.
- A changed temperature or pressure is a changed step in the comparison of two
  versions, and so reaches a recertification course.
- Seeded: the brewing windows of the four tea leaves (oolong 85-95, black tea
  90-100, jasmine 75-85, matcha 70-80), set also on a database seeded earlier,
  and the water temperature of the three brewed teas of the reference recipes.

**Recipe variants** (`008_recipe_variants.sql`: tables `recipe_variant` and
`recipe_variant_ingredient`, with two triggers). A drink is sold in sizes and
hot or iced; the pack's schema has one set of quantities per version.

- A variant is the same procedure with the quantities scaled: a `scale` for
  the whole drink, and a scale of its own for an ingredient that does not
  follow it (the leaf of a large tea that is brewed as ever is 1; the ice of a
  hot drink is 0, which leaves it out). It has no steps of its own, so it can
  prescribe nothing the version does not.
- `PUT /recipe-versions/{id}/variants` replaces the variants of a draft, and
  `GET /recipe-versions/{id}/variants/{code}` reads the version as one variant
  serves it, each quantity beside the one the version prescribes. The version
  itself lists its variants.
- **BR-08 covers every serving.** The equipment and ingredient checks are run
  again on the quantities of each variant, and what they find is reported
  under the same check with `variant` naming the serving. A large size that
  puts 27 g through a brewer that takes 25 fails the version, which cannot
  then be submitted. A violation of the version as written is reported once,
  not again for every variant.
- **BR-01 covers them.** Variants are content: they change only while the
  version is a draft, they are in the content hash (only where there are any,
  so earlier hashes stand), and after release the application refuses a change
  and two triggers refuse one that goes around it. A copy of a version and a
  rollback carry the variants over.
- Replacing the steps of a draft drops the scale of an ingredient the recipe
  no longer uses. Courses and sales are per version, not per variant: a
  trainee is certified on the drink, and a cup sold is a cup of the drink.

**The pictures of a lesson** (`009_lesson_media.sql`: table `lesson_media`).
The pack gives a lesson one `media_url`, "image upload or embedded video
link", and nowhere to keep an upload. A lesson may now carry up to eight
pictures, in order; `media_url` stays the link of an embedded video, and a
video is not uploaded to a lesson.

- `POST /lessons/{id}/media` (multipart, field `file`; PNG, JPEG, WebP or GIF,
  at most 5 MB) adds a picture, `DELETE /lesson-media/{id}` removes one, and
  `GET /lesson-media/{id}` serves it to any signed-in user, since a learner
  sees it in the lesson. Every rendering of a lesson lists its `media`, each
  with the `url` it is served at.
- What a file is, is decided by its first bytes, and its name has to agree: a
  script named `pour.png` is refused, and so is a PNG named `pour.jpg`.
- A picture goes where the trainer's own text goes. A lesson of a GENERATED
  module belongs to the recipe and takes none (`409 BR-30`); a technique gate
  of the MIXED module does. Pictures are added and removed only while the
  course is a draft, like everything else about it.
- Deleting a lesson deletes its pictures and their files. The files are kept
  under `Storage:LessonMediaRoot` (`storage/lesson-media` by default), behind
  `ILessonMediaStorage`, on the same local file store as the recordings of
  practicals.

**The quiz as a bank of questions** (`010_question_draw.sql`: column
`quiz.draw_per_module`). In the pack a quiz is its questions, all of them, the
same on every attempt, so a trainee who fails meets the very same questions on
the retake. A quiz may now draw: each attempt is given so many questions of
each module, and the next attempt is given others.

- `PUT /courses/{id}/quiz` takes `drawPerModule` (1 to 50; 0 turns the draw
  off; left out, it stays as it is), while the course is a draft like the rest
  of the quiz. The quiz answers with `drawPerModule` and `questionsPerAttempt`,
  what the draw comes to with the questions there are now.
- The draw is per module, not over the whole quiz: a module with fewer
  questions than the draw is asked all of them, and no module is ever left
  out. BR-35 keeps its point, and a failed attempt still says which modules to
  study again.
- Nothing about a draw is stored. It is fixed by the quiz, the enrolment and
  the number of the attempt (a hash of the four ids orders the questions of a
  module), so `GET /enrollments/{id}/quiz` serves the same questions however
  often it is asked, with the `attemptNo` they are for, and
  `POST /enrollments/{id}/quiz-attempts` is marked against exactly those. The
  score is over the questions drawn; an answer to a question that was not
  drawn is refused (`400`), not ignored.
- Attempt numbers are never reused, across a reset as well, so a retake is
  always another draw. It may share questions with the one before: a bank
  larger than the draw is what makes them differ.

**Feedback from the counter** (`011_recipe_feedback.sql`: table
`recipe_feedback`). In the pack a recipe travels one way: R&D writes it, staff
are trained on it, the counter makes it. What somebody learns making the drink
a hundred times, and what a customer says about it, has no way back. A remark
is now a record, about one released version, that R&D reads and answers.

- `POST /recipes/{id}/feedback` takes `{ source, category, content, rating?,
  recipeVersionId?, recipeStepId? }`; `category` is `PREPARATION_NOTE`,
  `COMMON_MISTAKE`, `TASTE` or `OTHER`.
  - `STAFF`: from a trainee or a trainer who was certified on a version of the
    drink, whatever became of the certificate since (`409
    FEEDBACK_REQUIRES_TRAINING` otherwise). It is about the latest version
    they were certified on unless they name one, and may name the step it
    concerns. Staff do not rate.
  - `CUSTOMER`: what a customer said, written down by a trainee or the branch
    manager of a branch where the drink is LIVE (`409 FEEDBACK_NOT_ON_SALE`
    otherwise), with the customer's `rating`, 1 to 5. The version is the one
    that branch sells; like the version of a sale (BR-24), nobody supplies it.
- A remark never changes a recipe. `POST /recipe-feedback/{id}/accept` and
  `/reject` (R&D Specialist or R&D Manager; a rejection needs a `note`) review
  it, once (`409 FEEDBACK_STATE`). An accepted remark stays open until
  `POST /recipe-feedback/{id}/address` names the later version of the same
  drink that took it in (`409 FEEDBACK_ADDRESSED_VERSION` for the same
  version, an earlier one or another drink). The author of the recipe is told
  of a new remark, and the author of the remark of each of the three
  outcomes.
- `GET /recipe-feedback` (`?recipeId=&state=&source=&category=&branchId=&mine=true`)
  and `GET /recipe-feedback/{id}` are open to every role, and what they return
  depends on who asks: head office everything, a branch manager what came from
  their branch, a trainee what they sent and the staff remarks R&D accepted or
  addressed, from any branch. Those are the notes worth knowing when making
  the drink.
- An accepted staff remark is shown in the course of the drink, as
  `fieldNotes`, to the trainer and to the learner. Like the reference values
  of a lesson (BR-22) the notes are read when the course is, and never stored
  with it: a published course is not edited by a remark, and nothing has to be
  republished.
  - A remark about a step is on the lessons that teach that step, in the SOP
    module and, where the step has a technique gate, in the TECHNIQUE module.
    A remark about the drink as a whole is on the COMMON_MISTAKES module.
  - A remark applies from the version it is about onwards, until the version
    that addressed it: the course of version 2 still shows a remark that
    version 3 took in, and the course of version 3 does not. A remark about a
    step of an earlier version is shown as a note on the drink, the steps of
    two versions not being the same rows.
  - What was rejected, what is not reviewed yet, and what a customer said are
    never in a course.
- `GET /recipes/{id}/feedback-summary` (head office) counts the remarks of a
  drink by state and source, with the customers' average rating overall and
  per version; `open` is what was accepted and no version has taken in yet,
  which is what the next draft should look at.

**Digitising an existing recipe.** UC-26 in the pack is a person typing the
chain's document into the structure. Here the model does the typing, and is
held to the document, without a schema change.

- `POST /recipe-versions/{id}/extract-document` takes the document of a drink
  of origin EXISTING, as `{ documentText, fileName? }` or as an uploaded .txt,
  .md or .docx (field `file`, at most 2 MB; a Word document is read without a
  document library, text only), and makes it the content of the draft. A
  drink that is new is drafted from a description instead
  (`409 EXTRACT_EXISTING_ONLY`).
- The model is asked to transcribe, not to write. Its answer must satisfy the
  schema of an extraction, which is made from the pack's draft schema at
  start-up so the two cannot drift: the same fields, plus `sourceQuote` on
  every step (the passage the step was taken from) and `unmapped` (what the
  document says that no field can hold).
- Every `sourceQuote` is looked for in the document; case, spacing and
  typographic punctuation aside, it has to be there. A step whose passage is
  not in the document is kept and flagged for the reviewer. An answer of which
  no step is in the document is not a transcription of it at all, and is
  treated as any non-conforming answer: retried once, then rejected unseen
  (BR-07).
- `GET /recipe-versions/{id}/extraction` is the report of the last extraction
  into a version: the document, each step with its passage and whether it was
  found, and the unmapped passages. It is the payload of the `AI_EXTRACT`
  audit entry, so it stays with the version after release, and it describes
  the draft as extracted, not as edited since. Every call is in `ai_draft_log`
  as for a generated draft (BR-06).
- From there the draft goes the way of any other: validated at once, repaired
  if need be, submitted, reviewed and released by somebody else (BR-05,
  BR-12), and on release the drink is on sale at the branches without a pilot
  (BR-36).

**Comparing versions and re-certification.** The pack stops at flagging: a
superseded version leaves its course OUT_OF_DATE and its certificates
NEEDS_RECERT, and a certified person could not be enrolled on the rebuilt
course again, since their passed enrolment on it still stands. Three things
close that loop, without a schema change.

- `GET /recipe-versions/{id}/diff` compares a version with the one that was in
  production before it (or with `?against=`), step by step. Two versions share
  no rows, so steps are lined up by their action text: the longest run both
  have in common is matched, what lies between two matches is paired off in
  order as reworded steps, and the rest was added or removed. A step that only
  moved down because another was inserted has not changed. For a step in both
  versions, `changedFields` names what differs (`actionText`, `equipmentClass`,
  `techniqueGate`, `durationSeconds`, `ingredients`, `dependsOn`), with the
  quantity of each ingredient before and after.
- `POST /courses` with `courseType: "RECERTIFICATION"` builds a course on a
  released version from that comparison. It has the seven modules of any
  course (BR-29), but its SOP module has a lesson only for each step that was
  added or changed, and names each step that is gone; its technique gates, and
  so its practical checklist, are those of the changed steps. It is refused
  for the first version of a recipe and when no step differs
  (`409 RECERTIFICATION`), and there is one per version beside the PRODUCT
  course (`409 BR-18`). `recertification` on the course says which version it
  starts from. Such a course is not rebuilt on a third version: a new one is
  built on the version that replaced it.
- It is for staff certified on an earlier version of the drink. Opening a
  class of it for a whole branch enrols those who were and leaves the others
  for the PRODUCT course; naming somebody who was not is refused
  (`409 RECERTIFICATION`). `GET /training-needs` lists them with the reason
  `RECERTIFICATION`, and no longer sends them to the whole course as well.
- The certificate earned on the newer version supersedes the holder's
  certificates on earlier versions of the same drink, whichever course they
  came from; they are kept and point at it (BR-15). The regulation counts a
  valid certificate on a version however it was earned.

**The learning path.** The regulation says which course types are mandatory
for a role and which type has to be passed first. The pack reports that; here
it is also what happens to a new member of staff, without a schema change.

- A path is not stored. `GET /me/learning-path` and
  `GET /learning-paths/{userId}` read it from the regulation in force, the
  published courses and what the user has passed: one stage per course type
  that is mandatory for the user's role, prerequisite-free types first. A
  stage holds the published courses of its type that concern the user: a
  course built from no recipe concerns everybody, one built from a recipe
  version concerns those whose branch has that version on its menu. Each
  course is `CERTIFIED`, `ENROLLED`, `BLOCKED` or `AVAILABLE`.
- **Prerequisites are enforced.** None is seeded: induction and product
  training run side by side, so a newcomer studies the SOP of a drink before
  finishing induction (migration 021 removed the PRODUCT -> INDUCTION one).
  A training manager can still set one on a regulation; a course whose type
  has a prerequisite is then not assigned to somebody who never passed a course of that type. Opening a
  class naming such a person is refused (`409 PREREQUISITE`, each of them
  named in `details`); a class for a whole branch enrols those who qualify. A
  course once passed stays passed for this purpose.
- **A new user starts by themselves.** Creating a user assigns, self-paced
  (an enrolment that belongs to no class), every course of their path that is
  open to them, with the deadline of the regulation and a notification. With
  the seeded regulation a new trainee gets the induction course.
- **Passing a prerequisite opens the next stage.** When a certificate is
  issued on a course whose type other types require, the courses that this
  opens are assigned the same way: for a trainee, the PRODUCT courses of the
  drinks their branch sells. `POST /learning-paths/{userId}/assign` does it on
  request, for staff who were there before a course was published; publishing
  a course assigns it to nobody.
- **Due dates are followed up.** A background service of the API
  (`Scheduler:ReminderIntervalMinutes`, 60 by default; 0 turns it off) reminds
  a learner three days before a course is due, and reports a course that is
  past its due date to the learner and to the training managers. Each is said
  once per enrolment: the reminder is an audit entry of the enrolment
  (`REMIND_DUE`, `ESCALATE_OVERDUE`), and one made since the enrolment was
  last assigned is not repeated.
- The seed now includes a published induction course, "Welcome to the chain",
  and certifies the seeded trainees and trainer on it: they joined before the
  system existed. Without it nobody seeded could be enrolled on a PRODUCT
  course.

**Progress lesson by lesson** (`012_lesson_progress.sql`: table
`lesson_progress`). The SRS records progress per lesson (SCR-18).
- `POST /enrollments/{id}/lessons/{lessonId}/complete`, the learner's own
  action, marks a lesson read; the last unread lesson of a module completes
  the module, and the eligibility checker runs as for a module (BR-32).
- `GET /enrollments/{id}/modules` says per module `lessonsRead`,
  `lessonsTotal` and `readLessonIds`. Completing a whole module counts its
  lessons as read.
- `progressPercent` stays the share of modules complete, as BR-32 counts it.
- A module failed in the quiz, and a reset enrolment, start their lessons
  over: studied again means read again.

**Notifications in the application** (`013_notification_read.sql`: column
`notification.read_at`). Every notification is also kept for its user to read
in the application, whatever became of its e-mail and push.
- `GET /me/notifications` lists the caller's own, newest first and paged;
  `?unread=true` keeps those not read. `GET /me/notifications/unread-count`
  gives `{ count }` for a badge.
- `POST /me/notifications/{id}/read` marks one read (reading it again keeps
  the first time); `POST /me/notifications/read-all` marks them all and says
  how many. Somebody else's notification does not exist for the caller.

**Cancelling a class.** `POST /training-classes/{id}/cancel`, with an
optional `{ reason }`, takes a PLANNED or RUNNING class to CANCELLED, as the
state model gives the Trainer. The enrolments of the class still being
studied are closed and their learners notified with the reason (closing an
enrolment, this way or by `POST /enrollments/{id}/close`, also cancels its
open practical appointment and tells the learner); a passed or
locked enrolment stays as it is, and recorded attendance is kept. Not in the
contract table.

**A trainer who belongs to a branch** (SRS 3.10.2: a trainer sees only staff
assigned to their own branch). A trainer may be given a branch. Without one
(`trainer`) they train the whole chain, as before; with one (`trainer1` at
B01, `trainer2` at B02) they are scoped like the store-level roles: classes,
enrolments, learners, learning paths and the training-progress dashboard of
other branches do not exist for them, and a class can be opened at their own
branch alone. Courses stay chain-wide, since a course follows a recipe. A
session is taught by a trainer of the class's branch or by one of the whole
chain, as another branch's trainer could not see the class;
`GET /courses/{id}/eligible-trainers?branchId=` flags the others "belongs to
another branch".

## Known gaps

- The React frontend described by the developer pack is not part of this
  repository.

## Reference documents

Report 3 (the SRS) in the team's shared folder defines BR-01 to BR-22 and six
roles. The developer pack is newer and refers to BR-01 to BR-36, eight roles
and thirty-three screens; where the two differ, this code follows the pack.
