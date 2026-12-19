import { beforeAll, describe, expect, it, vi } from 'vitest'
import { api } from '../api/client'
import type { ScenarioApplied } from '../api/types'
import { useStore } from './useStore'

const st = () => useStore.getState()
let apply: (e: ScenarioApplied) => void

beforeAll(async () => {
  vi.spyOn(api, 'onScenarioApplied').mockImplementation((cb) => {
    apply = cb
    return () => {}
  })
  await st().init()
})

describe('tepsiden senaryo', () => {
  it('açık/kapalı durumu ve kazancı birlikte alır, diğer hoparlörlere dokunmaz, geri alınabilir', () => {
    const before = st().speakers
    expect(before.length).toBeGreaterThan(1)
    const [a, ...rest] = before
    apply({ name: 'Senaryo 2', speakers: { [a.id]: { mute: !a.mute, gainDb: -16 } } })
    expect(st().speakers[0]).toEqual({ ...a, mute: !a.mute, gainDb: -16 })
    expect(st().speakers.slice(1)).toEqual(rest)
    expect(st().auto[a.id]).toMatchObject({ gain: false }) // sonraki yeniden hesap ezmesin
    st().undo()
    expect(st().speakers[0]).toMatchObject({ mute: a.mute, gainDb: a.gainDb })
  })

  it('yalnız kazanç değişse de uygulanır; aynı durumda hiçbir şey değişmez', () => {
    const a = st().speakers[0]
    apply({ name: 'Senaryo 1', speakers: { [a.id]: { mute: a.mute, gainDb: -7 } } })
    expect(st().speakers[0].gainDb).toBe(-7)
    const same = st().speakers
    apply({ name: 'Senaryo 1', speakers: { [a.id]: { mute: a.mute, gainDb: -7 } } })
    expect(st().speakers).toBe(same)
  })
})
