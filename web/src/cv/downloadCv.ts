/**
 * Builds and downloads the CV as a PDF. The PDF engine (@react-pdf/renderer, about 1 MB) is loaded only here, on
 * demand: a visitor who never asks for the PDF never downloads it. Keep CvPdf.tsx out of every static import, or the
 * engine ends up in the main bundle again (fonts and layout code included).
 */
export async function downloadCvPdf(): Promise<void> {
  const { downloadCvPdf: build } = await import('./CvPdf');
  await build();
}
