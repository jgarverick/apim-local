type ToggleClient = { toggles(): Promise<string[]>; setToggles(disabled: string[]): Promise<string[]> };

/** Applies checkbox changes in order, based on the gateway's latest toggle state. */
export class PolicyToggleUpdates {
  private pending: Promise<void> = Promise.resolve();

  read(client: ToggleClient): Promise<string[]> {
    return this.enqueue(() => client.toggles());
  }

  update(client: ToggleClient, changes: Iterable<readonly [string, boolean]>): Promise<string[]> {
    const apply = async () => {
      const next = new Set(await client.toggles());
      for (const [name, checked] of changes) {
        if (checked) next.delete(name);
        else next.add(name);
      }
      return client.setToggles([...next]);
    };
    return this.enqueue(apply);
  }

  private enqueue<T>(operation: () => Promise<T>): Promise<T> {
    const result = this.pending.then(operation, operation);
    this.pending = result.then(() => undefined, () => undefined);
    return result;
  }
}
