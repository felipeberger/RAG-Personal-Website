import { describe, expect, it } from 'vitest';
import { classifyCvRequest } from './cvRequests';

// The chat answers a request to see or download the CV locally, without calling the assistant. A real question
// that merely mentions the CV ("What does his CV say about Rust?") must reach the assistant instead.

describe('requests to see the CV', () => {
  it.each([
    "Show me Felipe's CV", // the prefilled prompt
    "Felipe’s CV", // curly apostrophe
    'CV',
    'his CV',
    'show cv',
    'Show me his resume',
    'show me his résumé please',
    'Can I see his CV?',
    'Could I please view the CV',
    'I want to see his resume',
    "I'd like to see his CV",
    'Let me see the CV',
    'Open his CV',
    'Take a look at his CV',
    'display cv now',
  ])('"%s" shows the CV', (question) => {
    expect(classifyCvRequest(question)).toBe('show');
  });
});

describe('requests to download the CV', () => {
  it.each([
    'Download CV', // a suggestion button
    'Download his CV as a PDF',
    'download the resume',
    'Can I get his CV?',
    'Could you please send me his CV',
    'Send me your resume',
    'email me the CV',
    'Give me a PDF of his CV',
    'Save his CV',
    'Export cv',
    'share his cv with me',
  ])('"%s" downloads the CV', (question) => {
    expect(classifyCvRequest(question)).toBe('download');
  });
});

describe('questions that only mention the CV go to the assistant', () => {
  it.each([
    'What does his CV say about Rust?',
    'Does his CV mention Kubernetes?',
    'Is the CV up to date?',
    'Is his CV available for download?',
    'Does he have a CV?',
    'Tell me about his CV',
    'Where can I see his CV?',
    'Show me what the CV says about testing',
    'Which jobs on his CV involved Rust?',
    'Summarise his CV in three bullet points',
    "How long is Felipe's CV?",
  ])('"%s" is not a CV request', (question) => {
    expect(classifyCvRequest(question)).toBeNull();
  });
});

describe('other messages', () => {
  it.each([
    '',
    '   ',
    'Show me',
    'Download',
    'What is his experience with Rust?',
    'resumed work', // "resume" must be a whole word
    'Hello',
  ])('"%s" is not a CV request', (question) => {
    expect(classifyCvRequest(question)).toBeNull();
  });

  it('ignores a long message even if every word is a filler word', () => {
    expect(classifyCvRequest('please can you show me his cv now please can you show me his cv now please')).toBeNull();
  });

  it('ignores case, punctuation and extra spaces', () => {
    expect(classifyCvRequest('  SHOW   ME   HIS   CV!!!  ')).toBe('show');
    expect(classifyCvRequest('download... cv?')).toBe('download');
  });
});
