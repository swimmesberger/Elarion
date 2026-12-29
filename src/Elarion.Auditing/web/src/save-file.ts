/** Hands a file to the browser's download, under its name, or under `name` where the host does not let the page read it (CORS). */
export function saveFile(file: File, name: string): void {
  const url = URL.createObjectURL(file)
  const link = document.createElement("a")
  link.href = url
  link.download = file.name === "" ? name : file.name
  link.click()
  // The browser has begun to read it after the click; revoked at once, some browsers cancel the download.
  setTimeout(() => URL.revokeObjectURL(url), 60_000)
}
