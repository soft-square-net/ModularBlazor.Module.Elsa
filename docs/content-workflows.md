# Content workflows on Elsa

[العربية](content-workflows.ar.md)

This page is about the newsroom. Other business domains are on [Workflow providers](provider-workflows.md); a workflow
without a domain label is the newsroom's.

The part of the content-type workflows that lives in this module: one engine per tenant, press labels and the press
filter, the run activities with the questions they ask, and the two default workflows. NewsRoom's post workflows
[choose them](#workflows-chosen-in-newsroom); with an older NewsRoom they are tried with the [test start](#test-start).

It needs a Content whose workflow commands accept the owner's decision on `mark-processed`
([Content's workflow runs](https://github.com/soft-square-net/ModularBlazor.Module.Content/blob/main/docs/workflow-runs.md)).
Upgrade Content first. Content's per-tenant workflow switch stays **off** until every part of the plan is installed.

> **Warning: run workflows need that switch.** While it is off, Content refuses a run's commands. A run workflow, such
> as `newsroom-run-post`, starts, but its first step, **File the post**, keeps retrying, and the NewsRoom project stays
> `Approved`. **Until the switch may be turned on, do not list a run workflow in NewsRoom for a real tenant.**

## Settings

| Module setting | Default | On |
|---|---|---|
| `Elsa:PerTenantDatabases` | `false` | each tenant's workflows are in the `elsa` schema of that tenant's own database, with an engine each |
| `Elsa:PressFilter` | `false` | Elsa's API is checked by the press of each workflow and run, and web request activities are gone |
| `Elsa:Newsroom:TestStart` | `false` | a post run can be started by hand |

All three are off by default. In every mode each tenant gets the two default workflows, and the run activities follow
the rules below.

## One shared database

By default (`Elsa:PerTenantDatabases` off) all tenants are in one database, and each ships the same definition ids. Elsa's
own unique index on a definition's id and version has no tenant, so **the module changes that one index** in Elsa's
schema: `IX_WorkflowDefinition_DefinitionId_Version` becomes unique per tenant. Each engine start checks the index after
Elsa's migrations and widens it where needed; no row changes. **Check it at every Elsa upgrade**: an Elsa migration may
change that index or the table.

With `Elsa:RunMigrations` set to `false` the module changes nothing. Whoever migrates the schema must then run this, or
only one tenant gets the default workflows (the others stay not ready, PostgreSQL error `23505`). Replace `elsa` if
`Elsa:Schema` names another:

```sql
BEGIN;
DROP INDEX elsa."IX_WorkflowDefinition_DefinitionId_Version";
CREATE UNIQUE INDEX "IX_WorkflowDefinition_DefinitionId_Version"
    ON elsa."WorkflowDefinitions" ("DefinitionId", "Version", (COALESCE("TenantId", '')));
COMMIT;
```

An earlier version of the module can run on the widened index. Once two tenants have the same definition id and version,
Elsa's own index cannot be put back.

### Shared definitions

The workflows written in code (`newsroom-post`, `newsroom-content`) are stored once for all tenants, as rows with
`TenantId = '*'`, and Elsa's tenant filter shows those rows to every tenant. **They are read-only for every tenant.**
Saving, importing, publishing, retracting, reverting or deleting under such a definition id answers `403`, as does a new
workflow that takes one of their row ids. This holds with the press filter on and off, and for code that calls Elsa's
services. To change such a workflow, copy it under a new definition id. Only Elsa's own copy of the code into those rows,
at each start, writes them. Runs stay per tenant. With one engine per tenant nothing is refused: those rows reach that
tenant only.

**Earlier versions let a tenant write them.** Whoever held `workflow.design` for a whole tenant could retract or delete
such a workflow for every tenant, or publish one of their own under its id, which **every tenant then ran**. A start
repairs a retraction or a deletion of rows, as the populator stores the code again. It does not remove a workflow that
was added, and it cannot restore a row whose id was taken over (the press filter refused only this last one). At each
start the engine logs an error naming such rows, and changes nothing. To see them (replace `elsa` if `Elsa:Schema` names
another schema):

```sql
SELECT "Id", "DefinitionId", "Version", "TenantId", "MaterializerName", "IsPublished", "CreatedAt"
FROM elsa."WorkflowDefinitions"
WHERE ("TenantId" = '*' AND ("MaterializerName" <> 'CLR' OR "Id" <> "DefinitionId" || ':v' || "Version"))
   OR ("TenantId" IS DISTINCT FROM '*' AND "Id" ~ '^(newsroom-post|newsroom-content):v[0-9]+$');
```

No row is expected. If there are any, find out who added them and what their runs did (`elsa."WorkflowInstances"`, by
`DefinitionVersionId`; they ran in each tenant with that tenant's rights). Then, with a backup and every replica stopped,
delete those rows, and any `elsa."Triggers"` rows that name them in `WorkflowDefinitionVersionId`, and start again. Runs
that used a deleted row cannot be resumed.

## One engine per tenant

- PostgreSQL tenant databases only. For a tenant on another database server the engine logs an error when the tenant is
  initialized, and every Elsa request of that tenant answers `503` with the reason. Other tenants are not affected.
- Every engine has its own container, caches, scheduler and lock provider. It starts when the host initializes its
  tenant (or at first use) and migrates that database under a lock, so replicas may start together. It stops when the
  tenant is suspended or removed, or its database changes.
- `ConnectionStrings:elsa` is not used.

### Moving from the central database

**Nothing is moved for you.** Definitions, instances, journals and timers in the central `elsa` database stay there.
Authored definitions can be exported and imported; instances cannot be taken along, so they must end first.

1. Back up the central database and every tenant database.
2. Stop new work: approve no more proposals in NewsRoom, in any tenant, until step 7.
3. Drain: in each tenant list the instances that are not finished. Let them finish, or cancel them in Studio and complete
   their posts by hand in Content. A cancelled run takes its open questions back. Do not go on while one is left: after the
   switch nothing resumes it.
4. In each tenant, export every definition the tenant authored (Studio, or `bulk-actions/export/workflow-definitions`).
   The default workflows and the ones written in code need no export.
5. Stop **all** replicas of the workflow pool. Do not roll the change out one replica at a time: replicas in the two
   modes would both take the tenant's events.
6. Set `Elsa:PerTenantDatabases` to `true` on every replica and start them. Check the log for
   `Started the workflow engine of tenant …` for each tenant, and for no error about a tenant's database.
7. Import the exported definitions into their tenants, publish them, check NewsRoom's post workflows and bindings against them, and approve
   proposals again.

Keep the central database until the tenants are checked. To go back, drain again the same way, stop all replicas and set
the setting to `false`: what was created after the switch stays in the tenant databases and is not seen centrally.

## Press labels and the press filter

Every definition has a label: a press id, or `system` (also when it has none). A definition keeps the label it was made
with. The label is the `softsquare.press` custom property of a new definition. Without it, an author with the whole-tenant
right gets `system`, an author for exactly one press gets that press, and an author for several must give it.

Every run has its own press too: the press of its post, which the engine reads from Content when it starts the run
and stores with it. A run's label is its press, else its definition's label. So a run of a `system` workflow for a post
of press A is press A's run.

A post run starts only with a `system` definition or one of the post's own press. A content run takes its parent's press.

### Filter off (the default)

The API needs the right for the **whole tenant**, as before: `workflow.view`, `workflow.design` or `workflow.run`
([API permissions](../src/README.md#api-permissions)). A grant for one press opens nothing.

### Filter on

- Whoever holds the needed right for the whole tenant passes as before. Reading runs (the instance list, one instance,
  its journal, variables and execution state, and activity executions with their report and summaries; not exports) takes
  `workflow.view` **or** `workflow.run`.
- Whoever holds a workflow right for a press only passes with every whole-tenant right set aside for that call, and the
  filter limits it to those presses. A grant for a category or a section opens nothing.
- **A post's run also takes the post.** A press holder reads a run that is bound to a post, a content's run included,
  only when they may see that post. Content decides, through the platform's
  [run-record check](#a-press-and-a-posts-run); anything but its yes answers `404`.
- **No post's run is in a press holder's instance list**, or in its count. They open one from the post's **Workflow**
  panel. Whole-tenant holders see every run, and Content is not asked for them.
- The filter refuses whatever it does not know: a route that is not in its list is refused for everyone, tenant
  administrators included. What a caller may not read answers `404`; what they may read but not change answers `403`.
- A press-labelled definition is changed or run only by a holder of that press's right, or of the right for the whole
  tenant. A `system` definition is changed or run only with the whole-tenant right. A press holder reads (and exports)
  only the `system` definitions shipped with the module. Every other one, among them each definition without a label,
  answers `404` for a press. So when the tenant's own `system` workflow runs for a press's post, the press reads the run
  but not the definition behind it, and a viewer that draws the diagram from the definition has nothing to draw.
- Web request activities are not registered, so saved definitions that use them no longer run. Check before switching on.

| A press holder with | May, for their own press |
|---|---|
| `workflow.view` | read its definitions, the shipped `system` definitions and its runs (a post's run only if they may see the post) |
| `workflow.design` | create, change, publish and delete its definitions |
| `workflow.run` | start its definitions and read its runs (the same rule for a post's run) |

### A press and a post's run

The filter asks `IRunRecordAccess` about `content:post:{id}` and the post's **main** run, as the caller, with the
caller's own token. Content answers yes only when the caller may see the post as its pages decide it and the post stores
that run. So:

- The check only narrows. Without the press's workflow right, seeing the post opens nothing in Elsa.
- It is asked on **every** call that reads such a run, and nothing is remembered: access that ends, such as a shift,
  ends the reading with the next call. An open diagram makes many calls, and each costs one request to Content.
- It fails closed. If Content cannot be asked (`Runs:RecordCheckBaseUrl` unset, Content down or not installed), a press
  opens no post's run.
- A run Content has not stored on the post stays closed to press holders: one whose **File the post** step has not
  succeeded yet, also one waiting for moderation or faulted there, and any further run of the same post. Someone with
  the whole-tenant right can look at it.
- The run viewer signs in with its own token, which the platform accepts on Elsa's API and, besides, only on
  `GET /api/content/run-records/{type}/{id}/runs/{runId}`. A platform host without that rule refuses the check, and a
  press holder's diagram of a post's run does not open.
- A run without a post has nothing to ask about, and stays with its press.
- It decides **whether** a run opens, not what of it: whoever passes reads the whole run through Elsa's API.

### Who gains and who loses

With the filter **off** nobody gains or loses a right in Elsa's API.

With the filter **on**:

- Whole-tenant `workflow.view` holders also read runs: the instance list, instances, journals, variables and execution
  state (these needed `workflow.run`), and the activity execution report (it needed `workflow.design`).
- Whole-tenant `workflow.run` holders also read activity executions, their summaries and report (these needed
  `workflow.view` or `workflow.design`).
- Holders of a workflow right for a press gain the access in the table above; before, they had none.
- A call also needs the right that fits the route itself: a holder of `workflow.design` alone can no longer export a
  definition, which also needs `workflow.view`.
- Someone who lacks the needed right for the whole tenant but holds some workflow right for a press is treated as a
  press holder for that call: their other whole-tenant rights do not count in it.

### What a press's author may use

Someone who changes a workflow with a press's right may use only these activities. The check runs on save, on publish
and revert, and before a run (execute, dispatch):

- Run activities: `RunFilePost`, `RunProduceContents`, `RunContentTask`, `RunAssignReviewer`, `RunPublishWhenDue`,
  `RunReleaseLocks`, `RunNotifyWriter`.
- Run questions: `AskToHandIn`, `AskToReview`, `AskToHandOver`, `AskToPublish`, `AskToTakeDown`.
- Elsa's flow and timing steps: `Workflow`, `Flowchart`, `Sequence`, `StateMachine`, `Parallel`, `Fork`, `FlowFork`,
  `FlowJoin`, `FlowNode`, `FlowDecision`, `FlowSwitch`, `If`, `Switch`, `For`, `ForEach`, `ParallelForEach`, `While`,
  `Break`, `Start`, `End`, `Finish`, `Complete`, `Fault`, `SetName`, `SetOutput`, `SetVariable`, `Correlate`,
  `WriteLine`, `Event`, `Delay`, `StartAt`, `Timer`, `Cron`.

Everything else is refused, among it: the generic **Ask user** (its author writes the question and picks who is asked),
the older newsroom activities (their inputs name the post they act on), starting other workflows, publishing events and
tasks. Web request activities are refused for every author while the filter is on.

## Runs and their activities

**Step names are not private.** A post's [run timeline](../src/README.md#decision-tasks-the-run-timeline-and-the-viewer),
shown in ContentDesigner's **Workflow** panel, gives the names you give your steps to everyone who may see the post.
Write nothing in a step's name that they should not read. The shipped workflows' internal step names are not shown.

A **run** is the engine's record that a workflow instance works on one post of one press in one tenant. It is written
when the engine starts the instance, never from a request or an input. A workflow with a run activity is a run workflow.

- A run activity takes no post, content, press or run id. It uses the run record of the instance it is in, and works only
  when that record belongs to the same tenant and the same definition. Without one it fails. A forged or copied instance
  id gets nothing.
- In a run, the older newsroom activities fail: their inputs would name any post.
- Content is changed only through its workflow commands, and Content checks them again: the run bound to the post, the
  press, the version, and the right of the person who decided.

| Activity | What it does | Outcomes |
|---|---|---|
| File the post | binds the post to the run and files it in the project's Section; sends the project back to moderation when the Section does not serve its categories (by a category id, the Taxonomies term of a category, or `*`) | `Filed`, `NeedsModeration`, `ProjectEnded` |
| Produce the contents | runs a content workflow for each content; waits for the required ones, those added later included, not for optional ones; a failed or cancelled content run is shown to the unit's managers and leads | `Produced`, `ProjectEnded` |
| Content task | files one content, gives it to someone on shift, passes it on when that shift ends, reminds when it is late; shows that it is waiting while someone else locks it | `HandedIn`, `ProjectEnded` |
| Assign a reviewer | gives the processed post to the least loaded reviewer on shift; takes a review from nobody | `Assigned`, `Moved`, `ProjectEnded` |
| Publish when due | publishes a scheduled post at its time, with the right of whoever scheduled it | `Published`, `BackToDesk`, `ProjectEnded` |
| Release the run's locks | releases them | `Done` |
| Tell the writer | a live notification | `Done` |

### Questions

Asking a person and doing what they answered are **one** activity. The engine writes the question in English and Arabic,
picks who is asked, and stores with the task what the answer allows: its kind, the post, the press, the run, and for a
hand-over the new reviewer. A workflow's author places the question and sets its two escalation timers (`LeadAfter`,
`ManagerAfter`); they cannot change its words, who is asked or what the answer does.

| Question | Asked | Choices | The command |
|---|---|---|---|
| Ask the writer to hand in | the post's owner | Hand in | `mark-processed` |
| Ask the reviewer | the post's reviewer | Approve; Send back | `set-state` |
| Ask to hand over the review | holders of `content.transfer` on shift in the post's unit | Hand over; Keep | `assign` to the reviewer named in the question |
| Ask to publish | holders of `content.publish` on shift | Publish now; Schedule; Send back | `publish`, `schedule` or `set-state` |
| Ask to take down | holders of `content.publish` on shift | Take down, now or at a time; Keep it published | `unpublish` |
| (Ask to publish, after the publish checks stopped it) | holders of `content.publish` on shift | Publish anyway; Schedule anyway (both: holders of `content.publish-override` only, with a reason); Send back; Leave it | `publish` or `schedule` with `overrideReason`, or `set-state` |

- An answer is used **once**: its command carries the task's id, which Content takes only once.
- It is about the post as the person saw it when they opened the question. If the post changed since, Content refuses and
  the person is asked again. Any other refusal ends the activity with `Refused` and its reason, except the publish
  checks' (below).
- **The publish checks.** Before a version goes live Content asks every publish check (Module.Seo's, for one). When
  they stop a publish or schedule (422 with `checks`), *Ask to publish* does not fail: the answer is spent as having
  decided nothing, and the same people get a new question that lists what the checks found (blocking findings and
  checks that did not answer first, at most 12, with the fix when there is one). Who holds `content.publish-override`
  may choose **Publish anyway** or **Schedule anyway** with a reason (at most 300 characters); the command carries it
  as `overrideReason`, and Content keeps it, with the findings, in the post's history. Anyone else who is asked is
  refused those two choices and can **Send back** the post or **Leave it**: nothing is done, and nothing is asked
  until the post changes, when the publish question comes again from the start. A changed post also takes back an
  open findings question. If Content refuses an override (the person does not hold it on this post), the findings
  are asked again.
- Answering grants nothing: Content checks that the person may do it when the command arrives.
- A role question reaches people through their **shift** roles. A standing grant alone does not put someone on shift.
- If nobody is on shift, the unit's manager is told at once. A late question is reported to its holder when it is due,
  to the shift's leads after `LeadAfter` (default 1 hour) and to the manager after `ManagerAfter` (default 4 hours).
  Nothing is reassigned, cancelled or published for being late.
- Due times come from Content's processing times (section, else press, else the system default), and are never later
  than the end of the whole post when the run was started with one.
- If Elsa is down, nothing changes in Content. A restarted engine continues where it stopped.

## Grant permission

**Grant permission** (`SoftSquare.Newsroom.RunGrantPermission`) gives one permission on the run's own work to a person
while they work on it. It belongs to a run workflow: in any other it fails.

| Input | |
|---|---|
| `Permission` | The permission's name, written in the activity (it cannot be computed). |
| `UserId` | Who gets it. Empty: the step's assignee (a content run: the content's; a post run: the post's). |

It records the step and goes straight on (`Done`). The grant lasts only while the run does, so put steps that wait after
it: a workflow that ends right after it leaves nothing granted.

- **What may be granted.** The permissions the Elsa module setting `Elsa:Grants:Permissions` lists, separated by commas;
  default `content.richtext.basic,content.richtext.full`. A platform permission, `access.grants.manage`, `workflow.*`,
  `impersonation.*`, `*` and a permission that is blocked while acting are never granted, listed or not. Publishing
  checks the name against the setting; the run also checks that an installed module declares it.
- **Who may place it.** Writing or publishing a workflow with this step takes `workflow.design` **and**
  `access.grants.manage`, both for the whole tenant; anyone else gets `403`. Someone without them can still retract or
  delete it. A [press's author](#what-a-presss-author-may-use) cannot use it, and a workflow with it cannot be used as an
  activity of another. Starting a published one takes no more than starting any run.
- **Where.** Only on the run's work: the scope `content:{id}` for a content run; for a post run `post:{id}` and
  `content:{id}` of each content attached to it that is not archived. Never the press's, a category's or a unit's scope,
  which would reach other posts. These scopes open the one item; they add nothing to lists.
- **Following the assignee.** After a reassignment the former assignee's grant ends and the new one gets it. A named
  user keeps it whoever is assigned.
- **How long.** Until the scheduled end of the shift the holder is checked in to, in the work's unit (with no grace for
  checking out). Checking out ends it. With no such shift nothing is
  granted until they check in, and the run goes on. The same person's next shift does not renew it; only a reassignment
  grants again.
- **The end of the run.** Finished, cancelled (a killed project) or faulted: revoked at once. A faulted run that is run
  again gets it back.

Grants are kept in the platform's grant store under the source `workflow:{instanceId}`, which the run alone replaces: an
administrator's own grants are never touched. Events from Content and Shifts bring them up to date at once, and the
timer sweep (`Elsa:Newsroom:TimerSweepInterval`) catches a lost one; each grant also carries its shift's end as its
expiry. The platform caches rights, so a change can take a moment to be felt.

Changing the setting applies to running workflows at their next update. **Upgrade Content first**: an earlier Content
does not check the `post:` and `content:` scopes, so the grants would open nothing.

## Workflows chosen in NewsRoom

Since NewsRoom's post workflows, the moderator who approves a post chooses its workflow. NewsRoom stores the definition,
the exact version, the post's press and the time the whole post is due, and sends all four with the project's workflow
(`GET /api/newsroom/projects/{id}/workflow`). When the answer names a press, the engine:

- runs **exactly that version**. Without a version nothing starts;
- refuses a **draft**: the latest version when it is not published. An earlier version has been published and still runs;
- refuses it when Content says the post is of **another press** than the one it was chosen for;
- refuses a definition that is neither the system's nor labelled for the post's press, with the checks of saving and
  publishing repeated. This covers **every** chosen workflow, not only run workflows;
- passes the end time to a run workflow: **no task of the run, sub-workflows included, is due after it**. A workflow
  without run activities binds no run and gets no end time.

A refused start creates no instance and binds nothing. The project stays `Approved`; the reason is in the engine's log,
and the event is handled as any failed delivery (retried, then dead-lettered).

A project approved before the choice, or a NewsRoom from before it, sends no press. It then starts as before: the unit's
binding, the latest published version when none is pinned, and no end time. NewsRoom's post workflows list is not read by
the dry run, which still resolves post bindings.

### Upgrading

Upgrade **Content, then this module, then NewsRoom**. This module works with the older NewsRoom. An older version of this
module with the newer NewsRoom starts the chosen version but ignores its end time and does not check its press. Before
upgrading, drain as NewsRoom's README says under "Upgrading to post workflows". No setting of this module and no
released workflow changes, and there is no database migration.

## Default workflows

| Definition | Does |
|---|---|
| `newsroom-run-post` ("Newsroom post (decisions)") | file → produce → hand in → assign → review → publish; publish due posts; take down; release locks; tell the writer |
| `newsroom-run-content` ("Newsroom content task (run)") | one content task |

They ship as JSON files, are imported into each tenant and are read-only. A released version never changes: a change is
a new version beside it, and running instances stay on theirs. To make your own, copy one in Studio and change the copy.
The workflows written in code (`newsroom-post`, `newsroom-content`) stay registered and are not changed.

### Taking a published post down later

Choose **Publish now** in the publish question and tick *Ask about taking it down later*. The run then asks a holder of
`content.publish`, who may take it down now, or give a time. At that time the run sends `unpublish` as that person, and
Content checks their right then. Only the publication the question was about is taken down: if the post was published
again meanwhile, nothing happens. A post published by **Schedule** is not asked about; take it down by hand in Content.

## Test start

With `Elsa:Newsroom:TestStart` on:

```
POST /api/elsa/newsroom/test-start
{ "projectId": "…", "postId": 12, "sectionId": "…", "definitionId": "newsroom-run-post", "endsAt": "2030-01-01T12:00:00Z" }
```

It needs `workflow.design` for the whole tenant. `definitionId` and `endsAt` are optional. The project must be approved,
not over, and be about that post. The press comes from Content. `409` says why a run did not start; with the setting off
the route answers `404`. Do not leave it on in production.
