# Workflow providers

*[العربية](provider-workflows.ar.md)*

A module such as HR or finance can give the engine workflow steps and events without any change to the engine. It
declares them in its manifest (the platform's *workflow providers* page says how a module does that). This page says
what the engine does with them. The newsroom is not a provider: its workflows work as before, on their own identity.

## What has to be set

Nothing happens until all of this is set. With no module listed, the engine sends nothing for any provider, not even the
catalog request.

| Setting | Who sets it | What it is |
|---|---|---|
| `Elsa:Providers:{domain}` | a platform operator or the host's configuration | The module ids, comma separated, that may work in the domain, for example `Elsa:Providers:hr = leave`. |
| `Workflows:Domains:{domain}:ClientId` and `:ClientSecret` | the host only | The domain's own service client. |
| `Workflows:CatalogReader:ClientId` and `:ClientSecret` | the host only | The client that reads the provider catalog, and nothing else. |
| `Elsa:ProviderPollInterval` | optional | How often the catalog is read again. `00:00:30`. |
| `Elsa:ProviderRetryDelay` | optional | How soon a step that cannot go on tries again. `00:00:30`. |
| `Elsa:ProviderRecheckInterval` | optional | How often at least a wait for a signal looks again. `00:05:00`. |

**The list** is a setting of the `elsa` module. The host's settings API (`PUT /api/admin/modules/elsa/settings`) needs
`platform.modules.manage`, which platform operators hold. No module's manifest reaches another module's settings, the
engine has no route that writes the list, and nothing in a workflow reads or writes it. **A change takes effect when
the hosts that run `elsa` restart** (the module is not swapped while it runs); until then the engine keeps the old
list. The list is the same for all tenants. A module that is not on it gets nothing: no confirmation, no command, no
token of any domain, and none of its steps or default workflows appear.

**The identities** come from the host (platform change `workflow identities`; a host older than it does not keep module
settings out of these two sections, so use a host that has it). A listed domain without a client is reported as
*Domain listed but no identity*, and nothing is sent for it. The engine never uses another domain's client, and refuses
the newsroom's client (`elsa-workflows`) for another domain.

An administrator still grants each domain client the provider's command permission in each tenant. Listing grants
nothing.

> A module that runs **in the same process** as the engine can read the host's configuration like any code there. The
> separation holds between processes, and against workflows and their authors.

## The steps in the designer

For each listed, active provider the activity list has one step for each declared **action** and one for each declared
**signal**, in the category `Providers: {domain}`. There is no input for an address, a record, a module or a domain.

* The list changes without a restart: Elsa Studio asks for a fresh list when it loads, and again after a definition is
  saved or published. The engine also refreshes it at each poll.
* A provider that is removed or unlisted keeps its steps known, so workflows still load, but they are not offered.
* With the press filter on, someone with rights for a press only does not see provider steps at all.

An **action** has one input for each field of its input schema, and one outcome for each declared outcome. It has the
outputs *Version* and *Output*. It calls `POST /api/{module}/{declared path}` through the gateway as the domain's
client, in the run's tenant, with the platform's command envelope. The command is stored before it is sent, so a repeat
sends the same bytes under the same command id.

* **Expected version.** The platform's contract has no member that tells the engine a record's version. The engine
  takes it from a whole number `version` in a confirmed event payload whose schema declares it, and then from each
  command's answer. Otherwise the author writes *Expected version* in the step, except in a step that carries out a
  decision (next two points).
* **A person's answer applies only to the version it was asked about.** When **Ask user** asks in a record's run, the
  engine stores the record's version with the question. The command that carries the answer out expects that version,
  also when the engine has since learned a newer one, so the module can refuse it. Two cases fault the run, with nothing
  sent and the answer unused:
  * the module had said no version when the question was asked: a start event whose payload schema declares `version`
    avoids this;
  * the step has *Expected version*: leave it empty.

  So:
  * A command that finds the record changed is refused by the module. As for any version conflict (see **Never
    skipped**), the step keeps waiting and sends the same command again. **The engine does not ask again.** A wait that
    lasts becomes a [workflow problem](#workflow-problems).
  * This also holds when the run itself changed the record: put such a step before the question, not between the
    question and the command that carries out the answer.
  * A person who opens an older question after a change sees the record as it is now, but the answer still counts for
    the version at asking, and the module refuses it.
  * **Upgrading:** questions that were already open are carried out as before, with the latest version known when the
    command is built. Update all replicas together: an older one stores no version with a question, and sends the
    latest one.
* **A decision.** For an action with a decision permission the author names an **Ask user** step and one of its
  choices; both are written in the activity, not computed. At run time the engine takes the newest question that step
  asked in this run: it must be answered with that choice, and its answer is used for one command only. The command
  carries the answerer and the task id. No input names a person. The question gets an extra line, in the engine's
  words in English and Arabic, saying which module and action the answer is sent to and for which record. The module
  checks the person's permission itself.
* **The fields the person answered.** When the **Ask user** step has *Fields (JSON Schema)* (for example a `reason`),
  the engine puts each answered field into the command's `input` under the same name, for every input the action's
  input schema declares and the step does not write itself. So the module reads a typed reason as `input.reason`, with
  the schema's own type and checks; nothing else is added to the envelope, and no expression is needed. Rules:
  * A value written in the step wins over the answer of the same name. Leave the input empty to take the answer.
  * A required input may stay empty at publish when the named Ask user step asks for a field of that name; it is not
    required at publish then, but at run time. A person who leaves the field out gets the command refused by the
    action's schema check (the run faults with "The input of '…' does not fit: … required"), nothing sent and the
    answer unused. Make the field required in the question's schema as well, so the dialog does not allow it.
  * An optional input the person left out is simply not in `input`.
  * Without a decision step, or without answered fields, nothing changes: the input is built from the step's inputs only.
  * Fields the action's schema does not declare are not sent.
* **Never skipped.** When the provider cannot be used (not listed, no identity, removed, no answer, or an answer that
  may pass such as `503`, a missing route, `403 workflow-caller` or a version conflict), the step waits, writes why to
  the run's journal when the reason changes, and sends the same command again later. A refusal that cannot pass (`400`,
  `403 workflow-record`, `403 workflow-decision`, `409 workflow-command-id-reused`) faults the run with the reason.

A **signal** step waits for that signal about the run's record. It goes on only from a signal the owning module
confirmed for this run; resuming its bookmark through Elsa's API does nothing. A signal that comes before the run
reaches the step is kept.

## Approvers of this record

**Ask user** can ask whoever may approve the run's record, in place of one person or a role on a shift. The author writes
one thing in **Approvers of this record**: the key of an action, for example `approve`. No user, unit, permission or
expression is written. It needs **platform 1.0.0-preview.14** or later.

**Who may answer:** whoever holds the action's declared decision permission now in one of the units (or other scopes)
the record's module names, nearest first: through an Organisation position, a shift they are checked in to, or a grant on
that unit. A grant for the whole tenant and platform roles do not count. People the module excludes (the requester, say)
cannot answer, also not while acting as someone else.

> Everyone who qualifies sees the question's **title and message** and may open and answer it, also when the module
> names one person to be told first. Keep private details out of both.

**Who is told** is decided by the platform's "My work": the named person if they qualify, else the nearest level with
anyone. The others find the question under *I can also decide*. The first answer wins.

**What publishing refuses:** the choice together with a user, unit or role; a computed key; a workflow without steps of
the module, or with steps of two modules; an action the module does not declare with an approvers route, or for another
kind of record; and a step that sends this answer to an action with another decision permission. The version is the one
those steps use, else the highest declared with an approvers route.

**What the engine asks the module** (`POST` to the action's approvers route, as the domain's client, in the run's tenant,
about the record the run is bound to):

| When | If the module cannot be asked |
|---|---|
| Before the question is created | The step waits, says why in the run's journal, and tries again. No question exists yet. |
| Before an answer is stored, with the person and choice | `503`; nothing is stored. |
| When someone who holds the permission opens the question | The question opens by what the module said last. |

When the module **refuses** a person's choice, the answer gets `400` (`invalid-answer`, `not-allowed` on `choice`),
nothing is stored and the question stays open for others. The server log keeps the user and task ids; the run's journal
does not record a refusal. When the module's answer **changes**, the engine keeps it and tells "My work" again. The
permission never changes: if the declared action takes another one than when the question was asked, answers get `503`
until the workflow is cancelled or the module is put back.

Without anyone who qualifies, the question waits, and the journal says *No one can approve this yet*. The journal names
a level and a number, never people.

**Limits.** A record that moved is noticed when someone who holds the permission opens or answers the question; until
then "My work" lists it by the earlier answer, but every answer is checked against a fresh one. The engine does not tell
the requester that nobody can approve: that is for the record's module to show.

**An older platform.** The host does not check which platform a module was built for. On a platform without this feature
the module itself refuses to publish or run the choice; users and shift roles work as before. Update every host of an
installation together: "My work" must know the new kind of assignee, and the engine cannot see the platform of another
host.

## Notices

The engine subscribes to `#.workflow-signal.v1`. **A notice proves nothing.** The engine takes from it only which
module to ask and about what:

1. The type must be `{module}.workflow-signal.v1` for the module of the record it names. The envelope's source is not
   read.
2. The module must be listed. Otherwise the notice is dropped and nothing is sent.
3. The engine calls the declared confirm route as the domain's client, in the notice's tenant, **for every start and
   for every run a signal would wake**.
4. It uses only the answer: the area, the workflow and the payload. The payload must fit the declared schema.
5. **Start:** the engine offers a new run id (`wr` and 32 hex digits) and accepts only an id of that shape back. It
   creates the run only if there is none with that id, so a repeated notice starts one run. The workflow must be a
   published definition of the module's domain.
6. **Signal:** the answer must name the same run, record and area. Each happening wakes a run once.

`404 workflow-event` is final: the notice is dropped and logged. Any other failure, and a missing identity, makes the
engine ask the host to deliver the notice again.

## One definition, one domain

A definition belongs to one domain in every version (`softsquare.domain` in its custom properties). One without a label
that uses no provider step is the newsroom's, and nothing changes for it. A definition with provider steps gets their
domain on its first save. This holds for **every** writer, also one with rights for the whole tenant, and with the
press filter on or off:

* No steps of two domains, and no stated domain that differs.
* Outside the newsroom only neutral steps (control flow, timers, variables, **Ask user**) and the domain's own provider
  steps: no newsroom step, no events that other runs hear, no starting other workflows, no web requests.
* No press label, and not usable as a step of another workflow.
* A definition that had another domain's steps, a press label or runs does not take a new domain.

Publishing also refuses: a provider that cannot be used now, an undeclared action or signal, steps of two modules or two
kinds of record, a missing required input, and a decision that no question of the workflow gives. The newsroom's run
start refuses a definition of another domain.

**Who sees runs of other domains:** as for any workflow without a press, only holders of a workflow right for the whole
tenant. A press's user never sees them. There is no filter by area outside the newsroom. The run timeline still asks
only the modules in `Elsa:Timeline:RecordModules`; the engine adds none by itself.

## Default workflows

A listed provider whose domain has an identity gets its default workflow files imported into each tenant, in the format
of the workflows that ship with the engine: `{ "definitionId", "version", "name", "root" }`.

* The definition id starts with the module's id and `-`.
* The file passes the domain rules above and the checks of publishing.
* The imported workflow is **read-only**: Elsa's API cannot change, retract or delete it. Copy it under a new id.
* **A released version never changes.** Other content under a version the tenant has is refused and logged; add a
  higher version. An id that the tenant already uses for something else is left alone.

## Workflow problems

Stuck or failed work of a record is stored, and the tenant's **workflow problem contacts** are alerted. This covers the
runs that a module's record started. The newsroom's own runs are not watched.

| What happens | Becomes a problem | It closes |
|---|---|---|
| A step fails for good (the module refused for good, or any other failure of the run) | At once | When someone marks it handled |
| Nobody may approve a question for a record's approvers | At once (the next sweep) | By itself: someone may approve, or the question is closed |
| A step waits for a reason that is not normal: the module cannot be used, does not answer, refuses (a conflict included), answers something it did not declare, or cannot say who approves | After 15 minutes | By itself: the step goes on or waits normally, or the run ends |
| A start notice cannot be acted on (no published workflow, the module cannot be asked) | After 15 minutes | By itself when the notice works; or when someone marks it handled |
| A person has not answered, a timer runs, an event has not happened yet | Never | |

* **What is shown:** the module, the record's reference, the workflow's name, a reason in English or Arabic, and since
  when. The engine stores a reason code only: **nothing a module answered is kept or shown**, and no title or content of
  the record. The run's journal, with the full reason, stays with those who can see the run today.
* **Who sees it** (`GET /api/elsa/problems`; everyone else gets `404`):
  * whoever holds `workflow.run` for the **whole tenant**. They see the run's id too, and they name the contacts;
  * the **contacts**, at most 20, active members of the tenant. They see the list above, without the run's id, and get
    **no right** to open or change the record or the run.
* **Alerts** are items in **My work**, one for each contact and problem (`elsa:workflow-problem:{problem}~{user}`). No
  email is sent. An item closes with its problem. A person who stops being a contact loses their items; a new contact
  gets one for each open problem. While nobody is named, problems are still listed, and the page says that nobody is
  alerted.
* **Mark as handled** only closes the problem. It does not restart, cancel or change a run. It is offered for a failed
  step and for a start; the other problems close by themselves. A run's failure is not raised a second time.
* **A start notice** that failed five times is in the host's dead-letter list long before 15 minutes pass. After the
  cause is fixed, a platform operator delivers it again (`POST /api/admin/integration/dead-letters/elsa/replay`, which
  delivers all of the module's). A notice that failed before the module confirmed it is not proven: its problem names
  the record the notice named. A notice that the engine **drops** (for example, a workflow of another domain) is only
  logged, as before.
* **Settings:** `Elsa:Problems:After` (15 minutes) and `Elsa:Problems:SweepInterval` (30 seconds).
  A changed setting of the `elsa` module takes effect only after the hosts that run it are restarted.
* **The page** is the client module `soft.square.net.Module.Elsa.dll` (route `workflow-problems`): upload it on Client
  Modules. Its menu entry is shown to holders of `workflow.run`; contacts open it from My work. It and naming contacts
  need **platform 1.0.0-preview.15** or later.
* **Upgrading:** the migration `WorkflowProblems` adds three tables and one column. The first sweep looks at every
  record run stored so far, so **runs that failed before the upgrade are listed** (and alerted, once contacts are
  named). Update all replicas together: a step waiting in an older one notes no problem.

## Data

Table | What it holds
---|---
`workflow_record_runs` | What each run works on: domain, record, area, workflow version, as the module confirmed it.
`workflow_signals` | Signals confirmed for a run, and which step took each.
`workflow_commands` | Each command as it is sent.
`workflow_provider_declarations` | Declarations seen, so that workflows still load when a provider is gone.
`workflow_problems` | Problems, watched and raised, open and closed.
`workflow_problem_contacts` | Who is alerted.
`workflow_problem_alerts` | Each contact's My work item of each problem.

They are in the tenant's database (schema `elsa_events`); the migration is `ProviderRecordRuns`. Newsroom runs stay in
`workflow_runs`. The migration `RecordApprovers` adds to `decision_tasks` the module's rule and the asked action.
