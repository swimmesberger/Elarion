// The rollouts with their progress, and the releases. The module has no client event, so the page reads the rollouts again
// from time to time while one runs. Styling is design tokens and Elarion's components only.
import {useState} from "react"
import {Plus, RefreshCw} from "lucide-react"
import {useQuery} from "@tanstack/react-query"
import {Button, cn, PageHeader} from "@swimmesberger/elarion-ui"
import {useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {AddReleaseDialog} from "./AddReleaseDialog.js"
import {useUpdatesClient} from "./client.js"
import {ReleaseList} from "./ReleaseList.js"
import {RolloutList} from "./RolloutList.js"

/** How often a running rollout is read again. */
export const FOLLOW_MS = 10_000

export function UpdatesPage() {
  const client = useUpdatesClient()
  const labels = useLabels()
  const [adding, setAdding] = useState(false)
  const mayList = useCanCall(client, "deviceUpdates.releases.list").allowed
  const mayAdd = useCanCall(client, "deviceUpdates.releases.add").allowed
  const rollouts = useQuery({
    queryKey: ["deviceUpdates.rollouts.list", {}],
    queryFn: async ({signal}) => (await client.call("deviceUpdates.rollouts.list", {}, {signal})).items,
    refetchInterval: ({state}) => state.data?.some((rollout) => rollout.state === "Running") === true ? FOLLOW_MS : false,
  })
  const releases = useQuery({
    queryKey: ["deviceUpdates.releases.list", {}],
    queryFn: async ({signal}) => (await client.call("deviceUpdates.releases.list", {}, {signal})).items,
    enabled: mayList,
  })
  const isFetching = rollouts.isFetching || releases.isFetching
  const refresh = () => {
    void rollouts.refetch()
    if (mayList) void releases.refetch()
  }
  return (
    <section className="flex flex-col gap-8">
      <PageHeader
        title={labels.t("deviceUpdates.title")}
        description={labels.t("deviceUpdates.description")}
        actions={
          <>
            <Button type="button" variant="outline" size="sm" onClick={refresh} disabled={isFetching}>
              <RefreshCw aria-hidden className={cn(isFetching && "animate-spin")}/>
              {labels.t("deviceUpdates.refresh")}
            </Button>
            {mayAdd && (
              <Button size="sm" onClick={() => setAdding(true)}>
                <Plus aria-hidden/>
                {labels.t("deviceUpdates.add.open")}
              </Button>
            )}
          </>
        }
      />
      <RolloutList query={rollouts}/>
      {mayList && <ReleaseList query={releases} rollouts={rollouts.data ?? []}/>}
      <AddReleaseDialog open={adding} onOpenChange={setAdding}/>
    </section>
  )
}
