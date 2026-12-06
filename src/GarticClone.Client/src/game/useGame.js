import { useSyncExternalStore } from 'react'

export function useGame(game) {
  return useSyncExternalStore(game.subscribe, game.getSnapshot, game.getSnapshot)
}
