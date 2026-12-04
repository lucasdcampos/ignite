# Home artwork

`src/Ignite.App/Assets/Images/ps5.png` is a generated 1024 × 1536 transparent product
illustration, made with the built-in image generation tool for the Home redesign.
It is embedded by the existing image resource rule and uploaded by `Ui/ConsoleArt`.
At load time, `Platform/ImageDownsampler` builds successive half-size levels in memory
with a 2 × 2 area average. RGB is weighted by alpha and converted back to straight alpha,
so transparent pixels do not introduce dark fringes. The renderer chooses the smallest
level at least as tall as the image's physical display size (including framebuffer scale),
then uses [SDL linear filtering](https://wiki.libsdl.org/SDL3/SDL_SetTextureScaleMode).
This avoids undersampling the 1536-pixel source directly at the responsive welcome size
or 112-unit card size. Levels are generated and uploaded once, with no per-frame resizing;
SDL frees the textures with the renderer. The source PNG stays unchanged.
The welcome uses a blue tint. `ConsoleArt.DrawImage` fades the artwork's own alpha with
a smooth vertical profile, reaching zero before the banner's clipping edge; no opaque
rectangle is painted over the page background. Cards use the artwork's original colors,
with reduced opacity for unavailable consoles. The blue horizon is a curved gradient mesh
with diffuse lighting and transparent edges, drawn by `LauncherGraphics`. Rounded card and
navigation gradients preserve their antialiased silhouettes. This adds no runtime dependency.

Generation prompt:

> Use case: product-mockup. Asset type: transparent PNG cutout for a dark PlayStation 5 Remote Play desktop app welcome hero and small device thumbnails. Create ONE photorealistic studio product render of the original Sony PlayStation 5 console, standing vertically, viewed from a slight front three-quarter angle so the black center and two curved white outer fins are visible. Accurate recognizable original PS5 proportions: tall slim sculptural tower, curved white plates with protruding top tips, glossy black central body, subtle blue LED seams, tiny black pedestal. White/silver outer plates with soft cool blue rim light from upper right, left edges softly illuminated white, dark black center. Premium precise industrial product photography, realistic reflections, sharp silhouette. Entire single console fully in frame with modest transparent padding, centered in a portrait composition. Actual transparent background, no scenery, no floor, no environment, no typography, no extra controller, no UI, no text, no watermark. Must work as a bright silver thumbnail at 90 pixels tall and a moody large hero at 300 pixels tall.
