type ToggleClient = { toggles(): Promise<string[]>; setPolicyDisabled(policy: string, disabled: boolean): Promise<string[]> };

/** Applies checkbox changes in order, based on the gateway's latest toggle state. */
export class PolicyToggleUpdates {
  private pending: Promise<void> = Promise.resolve();

  read(client: ToggleClient): Promise<string[]> {
    return this.enqueue(() => client.toggles());
  }

  update(client: ToggleClient, changes: Iterable<readonly [string, boolean]>): Promise<string[]> {
    const requested = [...changes];
    const apply = async () => {
      for (const [name, checked] of requested)
        await client.setPolicyDisabled(name, !checked);
      return client.toggles();
    };
    return this.enqueue(apply);
  }

  private enqueue<T>(operation: () => Promise<T>): Promise<T> {
    const result = this.pending.then(operation, operation);
    this.pending = result.then(() => undefined, () => undefined);
    return result;
  }
}
