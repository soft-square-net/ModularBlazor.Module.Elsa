# Workflow admin pages

[العربية](admin-pages.ar.md)

The client module adds a **Workflows** menu group. Each page reads one route of the module and shows only what that
route lets the caller see; a caller with no right gets 404 and the page says there is nothing to see.

| Page | Route | Right | API |
|---|---|---|---|
| Workflows | `/workflows` | `workflow.view` | `GET /api/elsa/definitions` |
| Workflow runs | `/workflows/runs` | `workflow.view` | `GET /api/elsa/runs` |
| Workflow problems | `/workflow-problems` | `workflow.run` | `GET /api/elsa/problems` |
| Workflow providers | `/workflows/providers` | `workflow.run`, whole tenant | `GET /api/elsa/providers` |

## Workflows

The latest version of each workflow the caller may see: name, press label, version, published or draft, and whether it
ships with the module. A press's `workflow.view` reaches its own workflows and the shipped defaults. Where the
deployment serves Elsa Studio (`/studio/elsa`), the page offers it.

## Workflow runs

The tenant's **post** runs (a content's run is not listed), newest first. Filters, combined with AND:

* **Post state**: the post project's state in NewsRoom (`Approved`, `NeedsModeration`, `InProduction`, `ReadyForDesk`,
  `Scheduled`, `Published`, `Killed`). Read from NewsRoom once per project, when the list is built; a project NewsRoom
  does not answer for has no state, and matches no state filter. The page says when some could not be read.
* **Run status**: `running`, `waiting`, `completed`, `cancelled`, `faulted` (Elsa's sub status).
* **Shift running now** (`shiftId`): the runs of posts whose unit is the shift's unit. A post's unit is the Section its
  run was bound to, which is what the run's own steps use to find the running shift. The page lists the shifts Shifts
  says run now; it leaves the filter out where Shifts is not available to the caller.

`GET /api/elsa/runs?state=&status=&shiftId=&skip=&take=` answers `{ items, total, truncated, statesKnown }`. `take` is at
most 100. Press scoping: a tenant-wide `workflow.view` sees all runs, a press's right only runs of that press.

**Limit.** Only the newest 200 runs that the shift and press filters leave are looked at, because state and status are
read after that cut; `truncated` says there were more. Narrow the filters to reach older runs.

## Workflow providers

The listed, active providers of each business domain (see [Workflow providers](provider-workflows.md)) and the problems
the module logs about the listing. For whoever holds `workflow.run` for the whole tenant.
