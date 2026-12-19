import { connection, perform, protocols, state } from './bridge'
import type { Entry, Listing, Profile } from './bridge'

export type Side = 0 | 1
export interface Pane {
  id: string
  profileId: string
  list: Listing
  selected: Set<string>
  pending: boolean
  unavailable?: boolean
}
export interface Pair {
  id: string
  panes: [Pane, Pane]
  dual: boolean
  side: Side
}
export interface Location {
  endpoint:{profileId:string; sessionId:string}
  profile?:Profile
  path:string
  entries:Entry[]
}

export function createPane(profileId:string):Pane {
  return { id:crypto.randomUUID(), profileId, list:{path:'', parent:null, entries:[]}, selected:new Set(), pending:false }
}
export function createPair(left='', right='', dual=false):Pair {
  return { id:crypto.randomUUID(), panes:[createPane(left), createPane(right)], dual, side:0 }
}
export const fileProtocol = (p:Profile) => p.kind==='ssh' ? 'SFTP' : protocols[p.kind]
export const profileFor = (pane:Pane) => state.value!.profiles.find(p => p.id===pane.profileId)
export const place = (pane:Pane) => pane.profileId ? profileFor(pane)?.name ?? '服务器已移除' : '本地'
export const isDrives = (pane:Pane) => !pane.profileId && pane.list.path==='::drives'
export const connected = (pane:Pane) => !pane.profileId || connection(pane.profileId).files==='online'
export const session = (pane:Pane) => connection(pane.profileId).fileId
export function location(pane:Pane):Location {
  return {
    endpoint:{profileId:pane.profileId, sessionId:session(pane)},
    profile:profileFor(pane), path:pane.list.path,
    entries:pane.list.entries.filter(entry=>!entry.error && pane.selected.has(entry.path)),
  }
}
export function connectFiles(id:string) {
  if (!id || !['offline','failed'].includes(connection(id).files)) return
  return perform('file.connect',id)
}
export function disconnectFiles(id:string) {
  return perform('file.disconnect',id,{},connection(id).fileId)
}
