export type Purpose = "file" | "assist"
export interface Collaboration {
  id: string
  purpose: Purpose
  sender: string
  guest: string | null
  expires: number
  code: string | null
  phase: "open" | "checking" | "ready"
  hostConfirmed: boolean
  guestConfirmed: boolean
  invite?: string
  ticket?: string
}
