# Portfolio

Personal site for Rishi Raj DEV. Plain HTML, CSS and JavaScript, with no build step.

```bash
python3 -m http.server 4173 --directory portfolio
```

- `index.html`: all text, one section per project
- `styles.css`: layout and type
- `script.js`: the painting. WebGL2 brush strokes that move between pictures as you scroll. Edit the `scenes` table to change a picture, its colour or its position
- `assets/`: images and the font

Without WebGL2 the page shows ordinary pictures. With reduced motion turned on, the strokes stop drifting.

To host it on Vercel, set the project's root directory to `portfolio` and the framework preset to "Other".

The font is Mona Sans by GitHub; its license is in `assets/mona-sans-LICENSE.txt`.
