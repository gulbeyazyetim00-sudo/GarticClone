import { useEffect, useRef } from 'react'
import { CANVAS_W, CANVAS_H } from '../net/drawProtocol.js'
import { replay } from '../net/drawRenderer.js'
import { useFit } from './useFit.js'

/**
 * Read-only view of a finished drawing, rebuilt from the stroke store (fetched if pieces are missing).
 * Fills its container (scaled to fit); with `thumb` it is a small fixed-size preview instead.
 */
export default function StrokeView({ game, chainId, step, lastSeq, thumb = false }) {
  const canvasRef = useRef(null)
  const [stageRef, size] = useFit(CANVAS_W / CANVAS_H)

  useEffect(() => {
    const ctx = canvasRef.current.getContext('2d')
    const redraw = () => replay(ctx, game.store.messages(chainId, step))
    redraw()
    game.ensureDrawing(chainId, step, lastSeq)
    return game.store.subscribe(chainId, step, redraw)
  }, [game, chainId, step, lastSeq])

  if (thumb) return <canvas ref={canvasRef} width={CANVAS_W} height={CANVAS_H} className="thumb" />
  return (
    <div className="stage" ref={stageRef}>
      <canvas ref={canvasRef} width={CANVAS_W} height={CANVAS_H} className="stroke-view" style={{ width: size.w, height: size.h }} />
    </div>
  )
}
