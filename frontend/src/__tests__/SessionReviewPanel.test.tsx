import { fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import SessionReviewPanel, { formatTimestamp } from '../components/SessionReviewPanel';
import type { AlignmentEvaluationReport, AlignmentResult, SessionArtifactsDto } from '../types';

const SESSION_ID = '22222222-2222-2222-2222-222222222222';

const makeArtifacts = (overrides: Partial<SessionArtifactsDto> = {}): SessionArtifactsDto => ({
    video: { durationSeconds: 125, width: 1920, height: 1080, frameRate: 29.97, hasAudio: true },
    frames: [
        { index: 0, timestampSeconds: 0, fileName: 'frame_0001.jpg' },
        { index: 1, timestampSeconds: 65, fileName: 'frame_0002.jpg' },
    ],
    audioIntervals: [
        { startSeconds: 0, endSeconds: 50, isActive: true },
        { startSeconds: 50, endSeconds: 125, isActive: false },
    ],
    technicalEvents: [
        { index: 0, timestampSeconds: 3, eventType: 'o', category: 'Command', text: '$ docker build .', isAnchorable: true },
        { index: 1, timestampSeconds: 20, eventType: 'o', category: 'Output', text: 'just some chatter', isAnchorable: false },
        { index: 2, timestampSeconds: 42, eventType: 'o', category: 'Error', text: 'error CS1002: ; expected', isAnchorable: false },
        { index: 3, timestampSeconds: 70.9, eventType: 'x', category: 'ExitCode', text: 'exit code 0', isAnchorable: true },
    ],
    appliedReferenceOffsetSeconds: null,
    ...overrides,
});

const makeAlignment = (overrides: Partial<AlignmentResult> = {}): AlignmentResult => ({
    method: 'AutomaticDtw',
    estimatedOffsetSeconds: 12,
    appliedManualOffsetSeconds: null,
    confidenceScore: 0.86,
    matchedAnchorRatio: 1.0,
    isReliable: true,
    warningMessage: null,
    processingTimeMs: 42,
    matches: [
        {
            eventIndex: 0,
            logTimestampSeconds: 3,
            alignedVideoSeconds: 15,
            matchedFrameIndex: 0,
            matchedFrameFileName: 'frame_0001.jpg',
            similarityScore: 0.92,
            temporalResidualSeconds: 0,
            isMatched: true,
        },
        {
            eventIndex: 1,
            logTimestampSeconds: 20,
            alignedVideoSeconds: 32,
            matchedFrameIndex: null,
            matchedFrameFileName: null,
            similarityScore: 0,
            temporalResidualSeconds: 0,
            isMatched: false,
        },
        {
            eventIndex: 2,
            logTimestampSeconds: 42,
            alignedVideoSeconds: 54,
            matchedFrameIndex: null,
            matchedFrameFileName: null,
            similarityScore: 0,
            temporalResidualSeconds: 0,
            isMatched: false,
        },
        {
            eventIndex: 3,
            logTimestampSeconds: 70.9,
            alignedVideoSeconds: 83,
            matchedFrameIndex: 1,
            matchedFrameFileName: 'frame_0002.jpg',
            similarityScore: 0.8,
            temporalResidualSeconds: 0.1,
            isMatched: true,
        },
    ],
    ...overrides,
});

const getVideo = () => screen.getByTestId('review-video') as HTMLVideoElement;

describe('SessionReviewPanel', () => {
    it('renders the video player bound to the session video endpoint with metadata', () => {
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        const video = getVideo();
        expect(video).toHaveAttribute('controls');
        expect(video).toHaveAttribute('src', `/api/sessions/${SESSION_ID}/video`);

        expect(screen.getByTestId('meta-duration')).toHaveTextContent('02:05');
        expect(screen.getByTestId('meta-resolution')).toHaveTextContent('1920×1080');
        expect(screen.getByTestId('meta-fps')).toHaveTextContent('29.97 fps');
        expect(screen.getByTestId('meta-audio')).toHaveTextContent('Audio track present');
    });

    it('reports a missing audio track', () => {
        const artifacts = makeArtifacts({
            video: { durationSeconds: 10, width: 640, height: 360, frameRate: 25, hasAudio: false },
            audioIntervals: [],
        });
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={artifacts} />);

        expect(screen.getByTestId('meta-audio')).toHaveTextContent('No audio track');
        expect(screen.queryByRole('group', { name: /audio activity timeline/i })).not.toBeInTheDocument();
    });

    it('renders keyframe thumbnails with formatted timestamps and seeks on click', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        const strip = screen.getByRole('list', { name: /extracted keyframes/i });
        const images = within(strip).getAllByRole('img');
        expect(images).toHaveLength(2);
        expect(images[1]).toHaveAttribute('src', `/api/sessions/${SESSION_ID}/frames/frame_0002.jpg`);
        expect(within(strip).getByText('01:05')).toBeInTheDocument();

        await user.click(within(strip).getByRole('button', { name: /frame at 01:05/i }));

        expect(getVideo().currentTime).toBe(65);
    });

    it('renders the audio activity timeline proportionally and seeks on click', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        const timeline = screen.getByRole('group', { name: /audio activity timeline/i });
        const segments = within(timeline).getAllByRole('button');
        expect(segments).toHaveLength(2);
        expect(segments[0]).toHaveStyle({ width: '40%' });
        expect(segments[1]).toHaveStyle({ width: '60%' });

        await user.click(within(timeline).getByRole('button', { name: /silent audio 00:50 to 02:05/i }));

        expect(getVideo().currentTime).toBe(50);
    });

    it('shows only anchorable events by default and toggles to all events', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        const list = () => screen.getByRole('list', { name: /technical events/i });
        expect(within(list()).getAllByRole('button')).toHaveLength(2);
        expect(within(list()).getByText('$ docker build .')).toBeInTheDocument();
        expect(within(list()).queryByText('just some chatter')).not.toBeInTheDocument();
        expect(screen.getByRole('button', { name: /anchorable only/i })).toHaveAttribute('aria-pressed', 'true');

        await user.click(screen.getByRole('button', { name: /all events/i }));

        expect(within(list()).getAllByRole('button')).toHaveLength(4);
        expect(within(list()).getByText('just some chatter')).toBeInTheDocument();
        expect(screen.getByRole('button', { name: /all events/i })).toHaveAttribute('aria-pressed', 'true');

        await user.click(screen.getByRole('button', { name: /anchorable only/i }));

        expect(within(list()).getAllByRole('button')).toHaveLength(2);
    });

    it('renders category badges, timestamps and monospace previews for events', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        await user.click(screen.getByRole('button', { name: /all events/i }));

        const list = screen.getByRole('list', { name: /technical events/i });
        for (const category of ['Command', 'Output', 'Error', 'ExitCode']) {
            expect(within(list).getByText(category)).toBeInTheDocument();
        }
        expect(within(list).getByText('01:10')).toBeInTheDocument();
        expect(within(list).getByText('error CS1002: ; expected').tagName).toBe('CODE');
    });

    it('seeks the video to the event timestamp when no reference offset is applied', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts()} />);

        await user.click(screen.getByRole('button', { name: /\$ docker build \./i }));

        expect(getVideo().currentTime).toBe(3);
    });

    it('adds the applied reference offset when seeking from an event', async () => {
        const user = userEvent.setup();
        render(
            <SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts({ appliedReferenceOffsetSeconds: 4.5 })} />,
        );

        await user.click(screen.getByRole('button', { name: /\$ docker build \./i }));

        expect(getVideo().currentTime).toBe(7.5);
        expect(screen.getByText(/shifted by the reference offset of 4\.5s/i)).toBeInTheDocument();
    });

    it('never seeks to a negative time when the offset is negative', async () => {
        const user = userEvent.setup();
        render(
            <SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts({ appliedReferenceOffsetSeconds: -10 })} />,
        );

        await user.click(screen.getByRole('button', { name: /\$ docker build \./i }));

        expect(getVideo().currentTime).toBe(0);
    });

    it('shows an empty state when no events match the filter', () => {
        const artifacts = makeArtifacts({
            technicalEvents: [
                { index: 0, timestampSeconds: 1, eventType: 'o', category: 'Output', text: 'noise', isAnchorable: false },
            ],
        });
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={artifacts} />);

        expect(screen.getByText(/no events to show/i)).toBeInTheDocument();
    });

    it('renders the alignment status summary card when alignment results are present', () => {
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts({ alignment: makeAlignment() })} />);

        expect(screen.getByTestId('alignment-method')).toHaveTextContent('Automatic DTW');
        expect(screen.getByTestId('alignment-offset')).toHaveTextContent('+12.00s');
        expect(screen.getByTestId('alignment-confidence')).toHaveTextContent('86%');
        expect(screen.getByTestId('alignment-time')).toHaveTextContent('42 ms');
        expect(screen.getByTestId('alignment-reliability')).toHaveTextContent('Reliable');
    });

    it('seeks to alignedVideoSeconds and shows similarity badges for matched events', async () => {
        const user = userEvent.setup();
        render(<SessionReviewPanel sessionId={SESSION_ID} artifacts={makeArtifacts({ alignment: makeAlignment() })} />);

        expect(screen.getByTestId('similarity-badge-0')).toHaveTextContent('92%');
        expect(screen.getByTestId('similarity-badge-3')).toHaveTextContent('80%');

        await user.click(screen.getByRole('button', { name: /\$ docker build \./i }));

        expect(getVideo().currentTime).toBe(15);
    });

    it('renders an inline recalibration form when alignment is unreliable and submits the new offset', async () => {
        const user = userEvent.setup();
        const onManualOffsetApplied = vi.fn().mockResolvedValue(undefined);
        const unreliable = makeAlignment({
            method: 'FallbackUncalibrated',
            estimatedOffsetSeconds: 0,
            confidenceScore: 0.1,
            isReliable: false,
            warningMessage: 'Automatic alignment could not match enough events.',
        });

        render(
            <SessionReviewPanel
                sessionId={SESSION_ID}
                artifacts={makeArtifacts({ alignment: unreliable })}
                onManualOffsetApplied={onManualOffsetApplied}
            />,
        );

        expect(screen.getByTestId('alignment-reliability')).toHaveTextContent('Needs calibration');
        expect(screen.getByText(/could not match enough events/i)).toBeInTheDocument();

        await user.type(screen.getByLabelText(/reference offset/i), '8.5');
        await user.click(screen.getByRole('button', { name: /recalibrate/i }));

        expect(onManualOffsetApplied).toHaveBeenCalledWith(8.5);
    });

    it('validates malformed ground-truth JSON before calling evaluation', async () => {
        const user = userEvent.setup();
        const onEvaluateAlignment = vi.fn();

        render(
            <SessionReviewPanel
                sessionId={SESSION_ID}
                artifacts={makeArtifacts({ alignment: makeAlignment() })}
                onEvaluateAlignment={onEvaluateAlignment}
            />,
        );

        await user.click(screen.getByText(/experimental alignment evaluation/i));
        fireEvent.change(screen.getByLabelText(/ground-truth json/i), { target: { value: 'not-json' } });
        await user.click(screen.getByRole('button', { name: /run evaluation/i }));

        expect(screen.getByText(/ground truth must be valid json/i)).toBeInTheDocument();
        expect(onEvaluateAlignment).not.toHaveBeenCalled();
    });

    it('runs experimental evaluation and renders the algorithm comparison table', async () => {
        const user = userEvent.setup();
        const report: AlignmentEvaluationReport = {
            toleranceSeconds: 2.0,
            evaluatedEventCount: 2,
            proposedDtw: {
                algorithmName: 'ProposedDtw',
                meanAbsoluteErrorSeconds: 0.25,
                medianAbsoluteErrorSeconds: 0.25,
                maxErrorSeconds: 0.5,
                withinTolerancePercent: 100,
                matchedEventPercent: 100,
                processingTimeMs: 42,
            },
            baselineGreedyOcr: {
                algorithmName: 'BaselineGreedyOcr',
                meanAbsoluteErrorSeconds: 3.1,
                medianAbsoluteErrorSeconds: 3.1,
                maxErrorSeconds: 5.0,
                withinTolerancePercent: 50,
                matchedEventPercent: 100,
                processingTimeMs: 12,
            },
            baselineRawTimestamp: {
                algorithmName: 'BaselineRawTimestamp',
                meanAbsoluteErrorSeconds: 12.0,
                medianAbsoluteErrorSeconds: 12.0,
                maxErrorSeconds: 12.0,
                withinTolerancePercent: 0,
                matchedEventPercent: 0,
                processingTimeMs: 0,
            },
        };
        const onEvaluateAlignment = vi.fn().mockResolvedValue(report);

        render(
            <SessionReviewPanel
                sessionId={SESSION_ID}
                artifacts={makeArtifacts({ alignment: makeAlignment() })}
                onEvaluateAlignment={onEvaluateAlignment}
            />,
        );

        await user.click(screen.getByText(/experimental alignment evaluation/i));
        fireEvent.change(screen.getByLabelText(/ground-truth json/i), {
            target: {
                value: JSON.stringify([
                    { eventIndex: 0, groundTruthVideoSeconds: 15.0 },
                    { eventIndex: 3, groundTruthVideoSeconds: 83.0 },
                ]),
            },
        });
        await user.click(screen.getByRole('button', { name: /run evaluation/i }));

        expect(onEvaluateAlignment).toHaveBeenCalledWith({
            groundTruth: [
                { eventIndex: 0, groundTruthVideoSeconds: 15.0 },
                { eventIndex: 3, groundTruthVideoSeconds: 83.0 },
            ],
            toleranceSeconds: 2.0,
        });

        const table = await screen.findByRole('table', { name: /alignment evaluation comparison/i });
        expect(within(table).getByText('Proposed DTW')).toBeInTheDocument();
        expect(within(table).getByText('Baseline Greedy OCR')).toBeInTheDocument();
        expect(within(table).getByText('Baseline Raw Timestamp')).toBeInTheDocument();
        expect(within(table).getAllByText('0.25')).toHaveLength(2);
        expect(within(table).getAllByText('100.0%')).toHaveLength(3);
        expect(within(table).getByText('42 ms')).toBeInTheDocument();
    });
});

describe('formatTimestamp', () => {
    it('formats seconds as mm:ss and clamps invalid input', () => {
        expect(formatTimestamp(0)).toBe('00:00');
        expect(formatTimestamp(65.9)).toBe('01:05');
        expect(formatTimestamp(3600)).toBe('60:00');
        expect(formatTimestamp(-4)).toBe('00:00');
    });
});