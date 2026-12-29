// The settings, read once for the list and for each setting's page: an application has tens of them, and both show the same.
import {useQuery} from "@tanstack/react-query"
import {useSettingsClient} from "./generated/module-client.js"

export function useSettings() {
  const client = useSettingsClient()
  return useQuery({queryKey: ["settings.list", {}], queryFn: ({signal}) => client.call("settings.list", {}, {signal})})
}
