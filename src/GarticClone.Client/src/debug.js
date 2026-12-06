import { useSyncExternalStore } from 'react'
import { DEFAULT_BATCH_RATE } from './net/batching.js'

// The "Debug" switch in the top bar. Kept for the browser session (a refresh keeps it, a new tab starts off).
const KEY = 'b2b.debug'
let on = false
try { on = sessionStorage.getItem(KEY) === '1' } catch { /* storage unavailable */ }
const subs = new Set()

export const getDebug = () => on
export function setDebug(value) {
  on = !!value
  try { sessionStorage.setItem(KEY, on ? '1' : '0') } catch { /* ignore */ }
  subs.forEach((fn) => fn())
}
export const subscribeDebug = (fn) => { subs.add(fn); return () => subs.delete(fn) }
export const useDebug = () => useSyncExternalStore(subscribeDebug, getDebug, getDebug)

/** With debug off the game runs with its normal settings; the debug choices only apply while it is on. */
export const effectiveSettings = (debug, chosen) =>
  debug ? chosen : { smooth: false, rate: DEFAULT_BATCH_RATE, deflate: false }
