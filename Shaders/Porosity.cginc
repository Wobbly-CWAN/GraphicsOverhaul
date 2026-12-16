// Graphics Overhaul: how porous the ground is, per world texel (SurfacePorosity.cs), on the accumulation's slots (0.5 m).
//   x the porosity: 0 sealed (water stays on top as a film: it shines, runs off and pools) to 1 soaking (it darkens and
//     barely shines; puddles come late, in hollows);
//   y how sure: 1 where the surface said what it is, less where it's broad (the game's "General": roads, pavements and
//     roofs alike), 0 where nothing said; a look may then lean on its own hint (Wet.shader's albedo stand-in).
// This file and SurfacePorosity.Measure are the only places that know where it comes from. Today that is a stopgap: the
// game's footstep labels (WobblySurface) through SurfacePorosity's small table. When PBR materials land, their per-material
// roughness and porosity become the source, and the labels' table the fallback for materials without them; the readers
// (GO_PorosityTexel here, GO_PorosityAt in Accumulation.cginc, SurfacePorosity.At in C#) keep their meaning.
#ifndef GO_POROSITY_INCLUDED
#define GO_POROSITY_INCLUDED

Texture2D<float2> _GOPorAtlas;

/// One texel of the porosity atlas (the accumulation's slots, by atlas texel).
float2 GO_PorosityTexel(int2 t) { return _GOPorAtlas.Load(int3(t, 0)); }

#endif
