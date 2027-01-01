/** QRLog's public WhatsApp line, digits only. The site and the operator console show the same one; a test compares them. */
export const SUPPORT_WHATSAPP = '994506001655'

/** Opens a chat with the support, the message already typed; the person sends it. */
export function whatsAppLink(message: string): string {
  return `https://wa.me/${SUPPORT_WHATSAPP}?text=${encodeURIComponent(message)}`
}
