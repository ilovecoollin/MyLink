// Generate a local, silent 1080p60 test clip. The receiver can check actual
// picture changes even when the player or compositor repeats a frame.
import { execFileSync } from "node:child_process"
import { mkdirSync } from "node:fs"

mkdirSync("artifacts", { recursive: true })
const filters = ["drawbox=x=80:y=350:w=1240:h=180:color=black:t=fill"]
for (let bit = 0; bit < 12; ++bit) {
  filters.push(
    `drawbox=x=${100 + 100 * bit}:y=380:w=80:h=110:color=white:t=fill:enable='mod(floor(n/${2 ** bit}),2)'`,
  )
}
execFileSync(
  process.env.MYLINK_FFMPEG || "ffmpeg",
  [
    "-hide_banner",
    "-loglevel",
    "error",
    "-f",
    "lavfi",
    "-i",
    "testsrc2=s=1920x1080:r=60:d=58",
    "-vf",
    filters.join(","),
    "-an",
    "-vcodec",
    "libx264",
    "-pix_fmt",
    "yuv420p",
    "-threads",
    "5",
    "-crf",
    "18",
    "-preset",
    "ultrafast",
    "-n",
    "artifacts/clock313.mp4",
  ],
  { stdio: "inherit", windowsHide: true },
)
