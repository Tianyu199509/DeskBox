// Run only after editing the source SVGs. No Node dependency at build or runtime.
// npm install --no-save --ignore-scripts @resvg/resvg-js@2.6.2
// node scripts/render-file-placeholders.cjs
const fs = require('node:fs');
const path = require('node:path');
const { gzipSync } = require('node:zlib');
const { Resvg } = require('@resvg/resvg-js');
const dir = path.resolve(__dirname, '../src/DeskBox/Assets/FilePlaceholders');

for (const name of ['document', 'folder', 'picture', 'application']) {
    const source = fs.readFileSync(path.join(dir, name + '.svg'));
    const image = new Resvg(source, { font: { loadSystemFonts: false } }).render();
    if (image.width !== 96 || image.height !== 96) throw new Error(name + ': expected 96x96');
    // resvg emits premultiplied RGBA. WriteableBitmap takes premultiplied BGRA.
    const pixels = image.pixels;
    for (let i = 0; i < pixels.length; i += 4) {
        [pixels[i], pixels[i + 2]] = [pixels[i + 2], pixels[i]];
    }
    fs.writeFileSync(path.join(dir, name + '.bgra.gz'), gzipSync(pixels, { level: 9 }));
}
