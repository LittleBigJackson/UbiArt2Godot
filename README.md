![the damn logo lmao](UbiArt2GodotLogo.svg)
# UbiArt2Godot
UbiArt2Godot is a project dedicated to bridging Ubisoft's UbiArt Framework and the Godot Engine through asset inspection, conversion, and compatibility tools.
The project's primary goal is to translate UbiArt assets and data into formats that can be understood and utilized by Godot, making it easier for developers, modders, and enthusiasts to explore UbiArt content and experiment with it in a modern, open-source game engine. From textures and materials to skeletons, animations, objects, and eventually complete scenes, UbiArt2Godot aims to make transferring UbiArt content into Godot as accessible and seamless as possible while preserving the original asset structures and relationships wherever possible.
Originally envisioned alongside [UbiArt Explorer](https://github.com/LittleBigJackson/ubiart-explorer), this project builds upon the research and experimentation involved in understanding UbiArt's internal asset formats and translating that knowledge into practical conversion technology.

Video Showcase Here:
[![Video Showcase](https://img.youtube.com/vi/liSD2jH4Pb8/default.jpg)](https://www.youtube.com/watch?v=liSD2jH4Pb8)

## Core Goals
- **Asset Conversion:** Convert UbiArt assets and data into Godot-compatible resources.
- **Structure Preservation:** Retain important relationships, hierarchies, and properties from the original UbiArt data.
- **Godot Integration:** Make converted assets usable within Godot projects and scenes.
- **Animation Support:** Explore the conversion of UbiArt skeletons, animation banks, and animation data.
- **Scene Compatibility [COMING SOON]:** Work toward translating UbiArt scenes and their contents into Godot's scene system.
- **Modding and Experimentation [MAYBE COMING SOON]:** Give the Rayman and UbiArt modding communities new opportunities to experiment with their assets.

## Current State
As of now, Only characters (in terms of anm.ckd, pbk.ckd, sprites, and skl.ckd) are only supported. Scene support will happen in the near future.

## Libraries
UbiArt2Godot uses the following libraries:
- **BinarySerializer** — A C# library for reading and writing binary data.
- **BinarySerializer.UbiArt** — An extension library providing serialization support for UbiArt formats, including formats used by games such as Rayman Origins and Rayman Legends.

- # Original Library Credits  Special thanks to **RayCarrot (@RayCarrot)** for creating the original BinarySerializer libraries.  Please check out and support the original projects:
- [BinarySerializer](https://github.com/BinarySerializer/BinarySerializer)
- [BinarySerializer.UbiArt](https://github.com/BinarySerializer/BinarySerializer.UbiArt) - [RayCarrot on GitHub](https://github.com/RayCarrot)
These libraries provide an important foundation for reading and processing UbiArt's internal asset formats.

## UbiArt Explorer
UbiArt2Godot is accompanied by **UbiArt Explorer**, a companion application designed to inspect, browse, and experiment with UbiArt assets.
While UbiArt2Godot focuses on bringing UbiArt content into Godot, UbiArt Explorer focuses on making those assets easier to examine and understand.
Together, the two projects provide different approaches to exploring the UbiArt ecosystem.

## Supported Games
As of now, UbiArt2Godot only supports
- Rayman Origins (Has some bugs)
- Rayman Jungle Run
- Rayman Fiesta Run (likely)
- Rayman Legends

More games will come in the near future.

## Development Status & Disclaimer
**Please keep in mind that both UbiArt2Godot and UbiArt Explorer are still in their early stages of development.** As these projects are being released to the public for the first time, you may encounter bugs, unexpected behavior, incomplete features, or compatibility issues when working with certain UbiArt assets.  This is completely expected at this stage!  Both projects are actively being developed, and updates, improvements, bug fixes, and additional features will be introduced over time.  Feedback, suggestions, and bug reports are always appreciated, as they help identify issues and make both projects better.
Thank you for your patience, understanding, and support. This is only the beginning!

## AI Development Acknowledgment
**UbiArt2Godot was developed with the assistance of Claude AI.**
Claude AI was used throughout the development process to help with programming, implementation, and development-related tasks.  This acknowledgment is included to provide transparency regarding the use of AI in the creation of this project.

## The Bigger Picture
UbiArt2Godot is part of a larger vision to make UbiArt-related development more accessible outside Ubisoft's original development ecosystem. It also serves as a stepping stone toward **UbiMaster Framework**, a separate Godot-based framework inspired by UbiArt's technology and development philosophy, and is to be used in "Rayman Sunrise". The project isn't simply about extracting assets. It's about opening new possibilities for working with, experimenting with, and potentially building entirely new experiences using the foundations of UbiArt.


**UbiArt meets Godot. A new way to explore, create, and experiment.**
