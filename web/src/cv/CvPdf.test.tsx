import { beforeAll, describe, expect, it } from 'vitest';
import { renderToBuffer } from '@react-pdf/renderer';
import { cv } from './cv';
import { CvPdfDocument, pdfMetadata } from './CvPdf';

// Renders the real PDF (about a second) and reads the document properties from its bytes: a viewer's title bar,
// screen readers and search tools use them. CvPdf is imported statically here on purpose, in a test only: the app
// itself must keep loading it on demand (downloadCv.ts).

describe('CV PDF', () => {
  let pdf = '';
  beforeAll(async () => {
    pdf = new TextDecoder('latin1').decode(await renderToBuffer(<CvPdfDocument />));
  });

  it('is a PDF', () => {
    expect(pdf.startsWith('%PDF-')).toBe(true);
  });

  it('carries a title, author, subject and language', () => {
    // The Info dictionary points at these strings: /Title n 0 R, /Author n 0 R, /Subject n 0 R.
    expect(pdf).toMatch(/\/Title \d+ 0 R/);
    expect(pdf).toMatch(/\/Author \d+ 0 R/);
    expect(pdf).toMatch(/\/Subject \d+ 0 R/);
    expect(pdf).toContain(`(${cv.name}, CV)`);
    expect(pdf).toContain(`(${cv.name})`);
    expect(pdf).toContain(`(${cv.headline})`);
    expect(pdf).toContain('/Lang (en-AU)');
  });

  it('asks the viewer to show the title instead of the file name', () => {
    expect(pdf).toContain('/DisplayDocTitle true');
  });

  it('keeps the built-in Helvetica faces (nothing is embedded)', () => {
    expect(pdf).toContain('/BaseFont /Helvetica');
    expect(pdf).not.toContain('/FontFile');
  });

  it('takes its properties from one place', () => {
    expect(pdfMetadata).toEqual({
      title: 'Felipe Berger, CV',
      author: 'Felipe Berger',
      subject: cv.headline,
      language: 'en-AU',
    });
  });
});
