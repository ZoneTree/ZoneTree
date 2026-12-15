import { defineComponent, html } from 'regor'

export function defineServerSpotlight() {
  return defineComponent(html`<aside class="zt-server" aria-labelledby="zt-server-title">
  <div class="zt-server-copy">
    <p class="zt-eyebrow">
      <Icon name="tabler:server"/> BUILT ON ZONETREE.SQL
    </p>
    <h2 id="zt-server-title">A database server.<br/>Microseconds away.</h2>
    <p>
      <strong>ZoneTree.Sql.Server</strong> is a relational database server with
      concurrent writers, parallel queries and serializable transactions by default.
      Run ztsqld on its own or host the server in your application. Clients use a
      language-independent wire protocol over TCP or Unix sockets.
    </p>
    <p>
      In our loopback TCP tests, ZoneTree.Sql.Server beat PostgreSQL and MySQL
      on median latency in <strong>52 of 52 query comparisons</strong>.
    </p>
    <div class="zt-server-links">
      <a class="zt-text-link" href="/docs/server/"
        >Explore ZoneTree.Sql.Server <Icon name="tabler:arrow-right"/></a>
      <a
        class="zt-text-link"
        href="https://www.nuget.org/packages/ZoneTree.Sql.Server/"
        target="_blank"
        rel="noopener"
        >Get the NuGet package <Icon name="tabler:arrow-up-right"/></a>
    </div>
  </div>
  <figure class="zt-server-visual" aria-labelledby="zt-server-caption">
    <div class="zt-server-wordmark">
      <Icon name="tabler:server"/><strong>ZoneTree<span>.Sql.Server</span></strong>
    </div>
    <code class="zt-server-commands"
      ><span><b>$</b> ztsqld run --data /srv/db</span><span><b>$</b> ztsql zt://app@db/shop</span></code>
    <table class="zt-server-figures">
      <caption id="zt-server-caption">Loopback TCP on one 20-core host</caption>
      <tbody>
        <tr><th scope="row">Four-table order lookup, median</th><td>24.11 µs</td></tr>
        <tr><th scope="row">Employee lookups, 20 readers</th><td>1_195_724/s</td></tr>
        <tr><th scope="row">SQL import, 3_919_015 rows</th><td>3.23 s</td></tr>
      </tbody>
    </table>
    <a class="zt-server-method" href="/docs/server/performance/"
      >Compare with PostgreSQL and MySQL <Icon name="tabler:arrow-right"/></a>
  </figure>
</aside>`)
}
