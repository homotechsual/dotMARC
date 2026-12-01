import React from 'react';
import Link from '@docusaurus/Link';
import {usePluginData} from '@docusaurus/useGlobalData';
import {useLocation} from '@docusaurus/router';
import OriginalContent from '@theme-original/BlogSidebar/Content';
import type {Props} from '@theme/BlogSidebar/Content';
import styles from './styles.module.css';

type ReleaseTag = {label: string; permalink: string; count: number};
const groups = [
  {title: 'Release type', labels: ['Major', 'Minor', 'Patch']},
  {title: 'Changes', labels: ['Security', 'Stability', 'New Features', 'Fixes']},
];

export default function BlogSidebarContent(props: Props): React.ReactElement {
  const tags = usePluginData('release-tags') as ReleaseTag[];
  const {pathname} = useLocation();
  const archivePath = pathname.replace(/\/page\/\d+\/?$/, '').replace(/\/$/, '');
  return (
    <>
      <OriginalContent {...props} />
      <section className={styles.tags} aria-label="Release tags">
        <h2 className={styles.title}>Browse by tag</h2>
        {groups.map(group => (
          <div key={group.title}>
            <h3 className={styles.groupTitle}>{group.title}</h3>
            <ul className={styles.links}>
              {group.labels.map(label => tags.find(tag => tag.label === label)).filter(tag => tag !== undefined).map(tag => (
                <li key={tag.permalink}>
                  <Link to={tag.permalink} className={styles.tag}
                    aria-current={archivePath === tag.permalink.replace(/\/$/, '') ? 'page' : undefined}>
                    {tag.label} <span className={styles.count}>({tag.count})</span>
                  </Link>
                </li>
              ))}
            </ul>
          </div>
        ))}
        <Link to="/releases-updates/tags/">All tags</Link>
        <div className="margin-top--md">
          <Link to="/releases-updates/all-releases/">All Release Notes</Link>
        </div>
      </section>
    </>
  );
}
