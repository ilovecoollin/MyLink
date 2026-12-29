export interface Device {
  id: string
  name: string
  kind: "desktop" | "laptop"
  lastSeen: number
  online: boolean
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
