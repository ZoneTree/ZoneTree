import { defineComponent, html } from 'regor'

export function defineServerSpotlight() {
  return defineComponent(html`<aside class="zt-server" aria-labelledby="zt-server-title">
  <div class="zt-server-copy">
    <p class="zt-eyebrow">
      <Icon name="tabler:server"/> BUILT ON ZONETREE.SQL
    </p>
    <h2 id="zt-server-title">A database server.<br/>Microseconds away.</h2>
    <p>
      <strong>ZoneTree.Sql.Server</strong> is a relational database server for
      .NET. Run ztsqld, a native executable, or host the server in your own
      application. Clients connect over TCP or Unix sockets with ADO.NET,
      Dapper, or a native client. Users, TLS, and administration in SQL come
      built in.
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
      <caption id="zt-server-caption">Through the server, on one machine</caption>
      <tbody>
        <tr><th scope="row">Point query, median</th><td>10.8 µs</td></tr>
        <tr><th scope="row">Transfers, 16 threads</th><td>174k/s</td></tr>
        <tr><th scope="row">Table scan</th><td>12M rows/s</td></tr>
      </tbody>
    </table>
    <a class="zt-server-method" href="/docs/server/performance/"
      >Native AOT, client and server in separate processes <Icon name="tabler:arrow-right"/></a>
  </figure>
</aside>`)
}
