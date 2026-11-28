# DXF viewer

The repository file page loads a local browser bundle of `dxf-viewer@1.0.51` with `three@0.186.1`. This Three.js release requires WebGL 2.

To reproduce the bundle, run the following commands in an empty directory.

```sh
npm install --ignore-scripts dxf-viewer@1.0.51 three@0.186.1 earcut@3.2.4 loglevel@1.9.2 opentype.js@1.3.4 esbuild@0.28.2
cat > entry.js <<'EOF'
import { DxfViewer } from "dxf-viewer";
import { Color } from "three";
window.SvnHubDxfViewer = { DxfViewer, THREE: { Color } };
EOF
npx --no-install esbuild entry.js --bundle --minify --platform=browser --target=es2020 --format=iife --legal-comments=linked --outfile=dxf-viewer.bundle.js
```

Copy the resulting JavaScript and its `.LEGAL.txt` file here. Refresh the package licenses alongside them when updating versions.
