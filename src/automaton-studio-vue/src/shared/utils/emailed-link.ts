import type { RouteLocationNormalizedLoaded } from 'vue-router'

/** Values of an emailed link: after the # (never sent to a server), or in the query of links sent before that. */
export function emailedLinkParams(route: RouteLocationNormalizedLoaded): URLSearchParams {
  const [beforeHash = '', hash] = route.fullPath.split('#')
  return new URLSearchParams(hash || beforeHash.split('?')[1] || '')
}
