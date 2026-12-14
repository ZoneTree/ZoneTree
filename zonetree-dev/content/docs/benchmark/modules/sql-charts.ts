import { createApp, html } from 'regor'
import { defineImageGallery } from '../../../ui/components/image-gallery'

// The static links also open the SVGs when JavaScript is unavailable.
const element = document.getElementById('sql-chart-viewer')
const links = Array.from(document.querySelectorAll<HTMLAnchorElement>('a[data-sql-chart]'))
if (element && links.length) {
  createApp({
    images: links.map(link => ({
      url: link.href,
      title: link.dataset.sqlChart,
      alt: link.querySelector('img')?.alt,
    })),
    components: { ImageGallery: defineImageGallery(links) },
  }, { element, template: html`<ImageGallery :images="images" label="Performance charts"/>` })
}
