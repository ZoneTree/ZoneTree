import { defineComponent, html } from 'regor'

export function defineSqlSpotlight() {
  return defineComponent(html`<aside class="zt-sql" aria-labelledby="zt-sql-title">
  <div class="zt-sql-copy">
    <p class="zt-eyebrow">
      <Icon name="tabler:database-search"/> BUILT ON ZONETREE
    </p>
    <h2 id="zt-sql-title">The SQL you know.<br/>ZoneTree's speed.</h2>
    <p>
      <strong>ZoneTree.Sql</strong> is a relational database that runs inside
      your .NET application. It speaks the SQL you know from SQLite, on
      ZoneTree's storage engine: commits append to a log instead of rewriting
      pages, readers never wait for writers, and queries run on every core.
    </p>
    <div class="zt-sql-links">
      <a class="zt-text-link" href="/docs/sql/"
        >Explore ZoneTree.Sql <Icon name="tabler:arrow-right"/></a>
      <a
        class="zt-text-link"
        href="https://www.nuget.org/packages/ZoneTree.Sql/"
        target="_blank"
        rel="noopener"
        >Get the NuGet package <Icon name="tabler:arrow-up-right"/></a>
    </div>
  </div>
  <figure class="zt-sql-visual" aria-labelledby="zt-sql-caption">
    <div class="zt-sql-wordmark">
      <Icon name="tabler:database-search"/><strong>ZoneTree<span>.Sql</span></strong>
    </div>
    <code class="zt-sql-query"
      ><span><b>SELECT</b> region, sum(total)</span><span><b>FROM</b> orders</span><span><b>GROUP BY</b> region;</span></code>
    <table class="zt-sql-speedups">
      <caption id="zt-sql-caption">Times faster than SQLite</caption>
      <tbody>
        <tr><th scope="row">Autocommit inserts</th><td>17.27×</td></tr>
        <tr><th scope="row">Point reads, 16 threads</th><td>5.72×</td></tr>
        <tr><th scope="row">Group 2M rows into 10 buckets</th><td>90.92×</td></tr>
      </tbody>
    </table>
    <a class="zt-sql-method" href="/docs/sql/performance/"
      >Same machine, data and durability <Icon name="tabler:arrow-right"/></a>
  </figure>
</aside>`)
}
