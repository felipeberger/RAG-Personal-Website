import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import CvView from './CvView';
import { cv } from './cv';

// The CV is a recruiter's main target: every section must be in the page at once, with no staged reveal.

describe('CvView', () => {
  const html = renderToStaticMarkup(<CvView />);

  it('renders every section immediately', () => {
    for (const heading of ['Summary', 'Education', 'Certification', 'Skills', 'Languages']) {
      expect(html, heading).toContain(`<h3>${heading}</h3>`);
    }
    for (const group of cv.experience) expect(html).toContain(`<h3>${group.heading}</h3>`);
  });

  it('shows every role of every group', () => {
    for (const role of cv.experience.flatMap((g) => g.roles)) expect(html).toContain(role.period);
  });

  it('has no hidden-until-revealed wrapper', () => {
    expect(html).not.toContain('cv-section');
  });

  it('does not use a blocking alert dialog for PDF failures (it has an inline status region instead)', () => {
    // The region exists in the markup only once there is a message; the source must not call alert().
    const source = import.meta.glob('./CvView.tsx', { query: '?raw', import: 'default', eager: true });
    expect(Object.values(source).join('')).not.toMatch(/\balert\(/);
    expect(Object.values(source).join('')).toContain('role="status"');
  });
});
