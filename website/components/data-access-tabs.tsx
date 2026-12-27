import { Tab as BaseTab, Tabs, type TabProps } from 'fumadocs-ui/components/tabs';
import type { ReactNode } from 'react';

// The data tiers of the documentation, in the order of their tabs: Elarion.Sql is the one shown first.
const tiers = ['Elarion.Sql', 'EF Core'];

/**
 * One example on both data tiers. Every group on the site shares the reader's choice, which the browser keeps.
 *
 * <DataAccessTabs>
 *   <Tab value="Elarion.Sql">…</Tab>
 *   <Tab value="EF Core">…</Tab>
 * </DataAccessTabs>
 */
export function DataAccessTabs({ children }: { children: ReactNode }) {
  return (
    <Tabs items={tiers} groupId="data-access" persist>
      {children}
    </Tabs>
  );
}

/** A tab whose content is in the exported page also while it is hidden, so the link check reads its links. */
export function Tab(props: TabProps) {
  return <BaseTab forceMount {...props} />;
}
