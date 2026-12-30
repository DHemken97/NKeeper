/** What Ctrl plus this typed character sends (Ctrl+C is 0x03); anything else is sent as it is. */
export function withCtrl(data: string): string {
  return /^[a-z@[\\\]^_ ]$/i.test(data) ? String.fromCharCode(data.toUpperCase().charCodeAt(0) & 0x1f) : data
}
