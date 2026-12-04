import { useLayoutEffect, useRef, useState } from 'react'

/**
 * Measures a flexible container and returns the largest box of the given aspect ratio that fits in it.
 * Attach `ref` to the container; use `size` ({ w, h } in px) for the element inside.
 */
export function useFit(aspect) {
  const ref = useRef(null)
  const [size, setSize] = useState({ w: 0, h: 0 })
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return undefined
    const measure = () => {
      const { clientWidth, clientHeight } = el
      const w = Math.max(0, Math.floor(Math.min(clientWidth, clientHeight * aspect)))
      const h = Math.floor(w / aspect)
      setSize((s) => (s.w === w && s.h === h ? s : { w, h }))
    }
    measure()
    const ro = new ResizeObserver(measure)
    ro.observe(el)
    return () => ro.disconnect()
  }, [aspect])
  return [ref, size]
}
