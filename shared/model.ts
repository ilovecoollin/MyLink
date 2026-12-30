export interface Device {
  id: string
  name: string
  nameRevision?: number
  assistId?: string
  kind: "desktop" | "laptop"
  lastSeen: number
  online: boolean
  desktop?: boolean
  deviceControl?: boolean
  desktopEnrolled?: boolean
  kbps?: number
  owner: boolean
}
export interface Session {
  workspace: string
  current: string
  owner: boolean
  devices: Device[]
}
export interface Login extends Session {
  loginKey?: string
}
export interface Pairing {
  code: string
  expires: number
}
