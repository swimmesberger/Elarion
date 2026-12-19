// Where the page will follow the jobs (spec 0082, FR-033): the one place a later subscription to the module's client
// event goes. The topic `jobs.changed` does not exist yet (it waits for spec 0085, a topic per tenant), so these hooks
// do nothing today and the page never polls; the lists and the detail read on open, after a change the page makes
// (the generated invalidations), and on the operator's refresh.
//
// Every read of the page is a TanStack Query under the key `[method, params]`: `["jobs.get", {id}]` for the detail,
// `["jobs.list", params]` for the list. A subscription therefore only has to touch those keys:
//
//   const {events} = useShell()
//   useEffect(() => events?.subscribe("jobs.changed", (change) => {
//     queryClient.invalidateQueries({queryKey: ["jobs.get", {id: change.id}]})   // or setQueryData to patch it
//   }), [events, queryClient, id])
//
// and on a reconnect (`events.onConnected`) invalidate both, since an event may have been lost. An event that names no
// job (FR-044) means "read again".

/** Keeps the open job current with its client events. Not wired yet: FR-033's topic does not exist. */
export function useFollowJob(jobId: string): void {
  void jobId
}

/** Keeps the job list current with the jobs' client events. Not wired yet: FR-033's topic does not exist. */
export function useFollowJobList(): void {}
